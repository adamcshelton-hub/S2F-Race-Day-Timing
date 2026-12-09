using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using S2F.RaceDayCheckout.Core.Models;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Business OneDrive sync via Microsoft Graph REST (<c>/me/drive</c> — shared race account).
/// Tuned for race-day cellular: small payloads, short timeouts, parallel session download.
/// </summary>
public sealed class GraphDriveSyncService : ICloudLibrarySync
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private const string GraphRoot = "https://graph.microsoft.com/v1.0";

    /// <summary>Serialize Graph RMW per current.jsonl path (Staffing withPathLock).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> MbPathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IGraphTokenProvider _tokens;
    private readonly HttpClient _http;

    public GraphDriveSyncService(IGraphTokenProvider tokens, HttpClient? http = null)
    {
        _tokens = tokens;
        // Per-op CancellationToken budgets cancel long transfers (parallel pack download).
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public bool IsAvailable => _tokens.IsSignedIn;

    public async Task<CloudSyncResult> RefreshOfficeListAsync(
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        string? protectSessionPath = null)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." };

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.OfficeListBudget);

        try
        {
            Directory.CreateDirectory(libraryRoot);
            var rootPath = NormalizeDrivePath(graphDriveRoot);
            status?.Report(string.IsNullOrEmpty(rootPath)
                ? "Checking office folders…"
                : $"Listing offices under {rootPath}…");

            var found = 0;
            List<string> absent;
            if (!string.IsNullOrEmpty(rootPath))
            {
                // Parent must exist. A 404 here is an empty children list — do not treat that
                // as "every office was deleted" and wipe the local cache.
                if (!await FolderExistsAsync(rootPath, budget.Token).ConfigureAwait(false))
                {
                    return new CloudSyncResult
                    {
                        Success = false,
                        Message = $"OneDrive folder “{rootPath}” was not found. Check the Graph folder path in Admin."
                    };
                }

                // Cellular: one children list under that folder (~9 names), not the whole drive.
                var remote = await ListChildFoldersAsync(rootPath, budget.Token).ConfigureAwait(false);
                absent = new List<string>();
                foreach (var officeName in PathService.AllowedOfficeFolders)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (!remote.Contains(officeName, StringComparer.OrdinalIgnoreCase))
                    {
                        absent.Add(officeName);
                        continue;
                    }

                    Directory.CreateDirectory(Path.Combine(libraryRoot, officeName));
                    found++;
                }
            }
            else
            {
                // No GraphDriveRoot: probe known names only — never list entire OneDrive root.
                // Parallel: this runs on startup, and serial GETs burn the 20s budget on cellular.
                var probes = PathService.AllowedOfficeFolders
                    .Select(async officeName => (
                        Name: officeName,
                        Exists: await FolderExistsAsync(officeName, budget.Token).ConfigureAwait(false)))
                    .ToArray();
                var results = await Task.WhenAll(probes).ConfigureAwait(false);
                absent = new List<string>();
                foreach (var (officeName, exists) in results)
                {
                    if (!exists)
                    {
                        absent.Add(officeName);
                        continue;
                    }

                    Directory.CreateDirectory(Path.Combine(libraryRoot, officeName));
                    found++;
                }
            }

            // Loop finished — every allowed office was confirmed present or absent.
            var removed = LibrarySessionCache.PruneOfficesConfirmedAbsent(
                libraryRoot, absent, protectSessionPath);

            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = found + removed,
                Message = FormatOfficeListMessage(found, removed)
            };
        }
        catch (OperationCanceledException)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Office check timed out (weak signal). Try again or pick an office already on this laptop."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Could not list offices: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> RefreshOfficeSessionsAsync(
        string libraryRoot,
        string graphDriveRoot,
        string officeName,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        string? protectSessionPath = null)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." };

        if (string.IsNullOrWhiteSpace(officeName)
            || !PathService.AllowedOfficeFolders.Contains(officeName, StringComparer.OrdinalIgnoreCase))
        {
            return new CloudSyncResult { Success = false, Message = "Unknown office." };
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.OfficeSessionsBudget);

        try
        {
            var rootPath = NormalizeDrivePath(graphDriveRoot);
            var officeLocal = Path.Combine(libraryRoot, officeName);
            Directory.CreateDirectory(officeLocal);
            var officeCloud = JoinDrivePath(rootPath, officeName);
            status?.Report($"Loading events for {officeName}…");

            if (!await FolderExistsAsync(officeCloud, budget.Token).ConfigureAwait(false))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"“{officeName}” was not found under OneDrive “{rootPath}”. Check the Graph folder path in Admin."
                };
            }

            // Full remote list required before prune — never delete on timeout/partial walk
            // (staff move events to Past Races; stale local folders under the old office must go).
            var (created, pruned, remoteCount) = await SyncOfficeSessionPlaceholdersAsync(
                    officeLocal, officeCloud, protectSessionPath, budget.Token)
                .ConfigureAwait(false);

            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = created + pruned,
                Message = FormatOfficeSessionsRefreshMessage(officeName, created, pruned, remoteCount)
            };
        }
        catch (OperationCanceledException)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = $"Loading events for {officeName} timed out. Local list unchanged — go Back and try again when signal is better."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Could not load events: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> RefreshFolderChildrenAsync(
        string libraryRoot,
        string graphDriveRoot,
        string relativeUnderLibrary,
        bool probeSessionLeaves = false,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        string? protectSessionPath = null)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." };

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(probeSessionLeaves
            ? GraphSyncPolicy.OfficeSessionsBudget
            : GraphSyncPolicy.OfficeListBudget);

        try
        {
            var rootPath = NormalizeDrivePath(graphDriveRoot);
            var relative = NormalizeDrivePath(relativeUnderLibrary);
            if (string.IsNullOrEmpty(relative))
                return new CloudSyncResult { Success = false, Message = "Folder path is required." };

            var localFolder = Path.Combine(libraryRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(localFolder);
            var cloudFolder = JoinDrivePath(rootPath, relative);
            status?.Report($"Listing {relative.Replace("/", " → ", StringComparison.Ordinal)}…");

            if (!await FolderExistsAsync(cloudFolder, budget.Token).ConfigureAwait(false))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"“{relative}” was not found on OneDrive."
                };
            }

            // 404 is not an empty folder — do not prune local names from a missing list.
            var items = await ListChildItemsAsync(cloudFolder, budget.Token, notFoundReturnsNull: true)
                .ConfigureAwait(false);
            if (items is null)
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"Could not list “{relative}” on OneDrive."
                };
            }

            var children = items
                .Where(i => i.IsFolder && !string.IsNullOrWhiteSpace(i.Name))
                .Select(i => i.Name!)
                .ToList();

            // Full one-level list is in hand. Drop local folders OneDrive no longer has
            // before any slower race-leaf probes. Do not walk deeper.
            var pruned = LibrarySessionCache.PruneImmediateFoldersNotOnRemote(
                localFolder, children, protectSessionPath);

            var created = 0;
            var sessions = 0;
            var probeNames = new List<string>();
            foreach (var name in children)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (IsSkippedChildFolderName(name))
                    continue;

                var localChild = Path.Combine(localFolder, name);
                if (!Directory.Exists(localChild))
                {
                    Directory.CreateDirectory(localChild);
                    created++;
                }

                if (probeSessionLeaves)
                    probeNames.Add(name);
            }

            if (probeSessionLeaves && probeNames.Count > 0)
            {
                status?.Report($"Checking races… 0/{probeNames.Count}");
                await using var gate = new AdaptiveTransferGate(
                    GraphSyncPolicy.DownloadParallelism,
                    GraphSyncPolicy.DownloadParallelismFloor);
                var done = 0;
                var sessionHits = new System.Collections.Concurrent.ConcurrentBag<string>();
                var probeTasks = probeNames.Select(async name =>
                {
                    await using (await gate.AcquireAsync(budget.Token).ConfigureAwait(false))
                    {
                        try
                        {
                            var runScoreCloud = JoinDrivePath(
                                cloudFolder, name + "/" + PathService.RunScoreFolderName);
                            if (await FolderExistsAsync(runScoreCloud, budget.Token).ConfigureAwait(false))
                                sessionHits.Add(name);
                            gate.NoteSuccess();
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (HttpRequestException ex) when (IsTransientGraphFailure(ex, out var retryAfter))
                        {
                            if (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests
                                or System.Net.HttpStatusCode.ServiceUnavailable)
                                gate.NoteThrottle(retryAfter);
                            // Treat as non-session on probe failure — next Refresh can retry.
                        }
                        catch
                        {
                            // Same — leave without RUNSCORE placeholder.
                        }

                        var n = Interlocked.Increment(ref done);
                        status?.Report($"Checking races… {n}/{probeNames.Count}");
                    }
                });
                await Task.WhenAll(probeTasks).ConfigureAwait(false);

                foreach (var name in sessionHits)
                {
                    var runScoreLocal = Path.Combine(localFolder, name, PathService.RunScoreFolderName);
                    if (!Directory.Exists(runScoreLocal))
                    {
                        Directory.CreateDirectory(runScoreLocal);
                        sessions++;
                    }
                }
            }

            var shown = children.Count(c => !IsSkippedChildFolderName(c));
            var removedNote = pruned > 0 ? $" {pruned} removed (not on OneDrive)." : "";
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = created + sessions + pruned,
                Message = sessions > 0
                    ? $"Found {children.Count} item(s), {sessions} event(s).{removedNote}"
                    : $"Found {Math.Max(created, shown)} folder(s).{removedNote}"
            };
        }
        catch (OperationCanceledException)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Folder list timed out. Try again when signal is better."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Could not list folder: " + ex.Message };
        }
    }

    private static bool IsSkippedChildFolderName(string name) =>
        string.Equals(name, PathService.RunScoreFolderName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, SharedFolderLinkService.DbsFolderName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Pre-Race", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("._", StringComparison.Ordinal)
        || string.Equals(name, PathService.AutosaveFolderName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>._checkin/manual_backup/**/*.jsonl</c> — append-only taps; never shrink on Graph pull.
    /// </summary>
    private static bool IsManualBackupJsonlPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)
            || !localPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            return false;
        var parts = localPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            if (string.Equals(parts[i], ManualBackupStore.FolderName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public async Task<CloudSyncResult> DownloadSessionAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        SessionDownloadOptions? options = null)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in — using local library." };

        try
        {
            var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
            if (relative is null)
                return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Ceiling for full packs. Mid-race announcer DB's refresh passes MidRacePublishBudget
            // on cancellationToken so the shorter budget wins.
            budget.CancelAfter(GraphSyncPolicy.SessionDownloadBudget);
            var dbsOnly = options?.DbsOnly == true;

            // Parallel per-file download (launch path). Folder ZIP on Business OneDrive is optional later.
            // Enumerate once, then download several files at a time.
            var slim = options?.Role == CheckoutRole.Announcer;
            var overlayOnly = options?.AutosaveOverlayOnly == true;
            var mbOnly = options?.ManualBackupOnly == true;
            status?.Report(
                dbsOnly ? "Listing announcer DB's…"
                : mbOnly ? "Listing Manual Backup…"
                : slim ? "Listing announcer files…"
                : overlayOnly ? "Listing live autosave…"
                : "Listing race files…");
            Directory.CreateDirectory(librarySessionPath);
            var jobs = new List<DownloadJob>();
            if (dbsOnly)
            {
                // Start at DB's — skip session-root listing (cellular).
                var dbsCloud = JoinDrivePath(relative, SharedFolderLinkService.DbsFolderName);
                var dbsLocal = Path.Combine(librarySessionPath, SharedFolderLinkService.DbsFolderName);
                await CollectDownloadJobsAsync(
                        dbsCloud, dbsLocal, librarySessionPath, jobs, budget.Token, options)
                    .ConfigureAwait(false);
            }
            else if (mbOnly)
            {
                // Start at ._checkin/manual_backup — skip session-root listing (cellular).
                var mbCloud = JoinDrivePath(
                    relative,
                    PathService.AppMetaFolderName + "/" + ManualBackupStore.FolderName);
                var mbLocal = Path.Combine(
                    librarySessionPath,
                    PathService.AppMetaFolderName,
                    ManualBackupStore.FolderName);
                await CollectDownloadJobsAsync(
                        mbCloud, mbLocal, librarySessionPath, jobs, budget.Token, options)
                    .ConfigureAwait(false);
            }
            else
            {
                await CollectDownloadJobsAsync(
                        relative, librarySessionPath, librarySessionPath, jobs, budget.Token, options)
                    .ConfigureAwait(false);
            }

            var maxBytes = dbsOnly
                ? GraphSyncPolicy.MidRaceMaxFileBytes
                : GraphSyncPolicy.FinishMaxFileBytes;

            // Full timing pack only. Announcer / DB's / autosave / Manual Backup pulls must not
            // treat files they never listed as deletions.
            var fullPack = !dbsOnly && !slim && !overlayOnly && !mbOnly;
            var cloudDeletes = new List<DownloadJob>();
            IReadOnlyList<DownloadJob> transferJobs = jobs;
            if (fullPack)
            {
                var index = SessionCloudFileIndex.Load(librarySessionPath);
                var keep = new List<DownloadJob>(jobs.Count);
                foreach (var job in jobs)
                {
                    var rel = Path.GetRelativePath(librarySessionPath, job.LocalPath);
                    if (SessionCloudFileIndex.ShouldDeleteInsteadOfDownload(
                            rel, File.Exists(job.LocalPath), job.Size, index))
                        cloudDeletes.Add(job);
                    else
                        keep.Add(job);
                }

                transferJobs = keep;
            }

            // Normal pack: skip when size matches AND local mtime is not older than OneDrive
            // (cellular). Same-size Entries.ini / RS edits still re-pull via lastModified.
            // Live _autosave reclaim always re-pulls — stale local overlay must not win after take-over.
            // Manual Backup jsonl (mbOnly SoftPull AND full Timing pack pull): only when remote
            // grew. Never replace a longer local — cellular Done timeout / mid-entry must not lose taps.
            var downloadQueue = transferJobs
                .Where(j => j.Size is null || j.Size.Value <= maxBytes)
                .Where(j =>
                {
                    if (overlayOnly)
                        return true;
                    if (mbOnly || IsManualBackupJsonlPath(j.LocalPath))
                    {
                        // Never clobber mid-entry current.jsonl: unknown remote size must not replace
                        // non-empty local; only pull when remote is strictly larger (phone append).
                        if (!File.Exists(j.LocalPath))
                            return true;
                        try
                        {
                            var localLen = new FileInfo(j.LocalPath).Length;
                            if (j.Size is not long mbRemoteSize)
                                return localLen == 0;
                            if (localLen >= mbRemoteSize)
                                return false;
                            return true;
                        }
                        catch { return true; }
                    }
                    try
                    {
                        if (!File.Exists(j.LocalPath))
                            return GraphSyncPolicy.NeedsSessionFileDownload(
                                localExists: false,
                                localLength: 0,
                                localLastWriteUtc: DateTime.MinValue,
                                remoteSize: j.Size,
                                remoteLastModifiedUtc: j.LastModifiedUtc);
                        var local = new FileInfo(j.LocalPath);
                        return GraphSyncPolicy.NeedsSessionFileDownload(
                            localExists: true,
                            localLength: local.Length,
                            localLastWriteUtc: local.LastWriteTimeUtc,
                            remoteSize: j.Size,
                            remoteLastModifiedUtc: j.LastModifiedUtc);
                    }
                    catch { return true; }
                })
                .ToList();

            if (downloadQueue.Count == 0 && cloudDeletes.Count == 0)
            {
                if (fullPack)
                    SessionCloudFileIndex.RememberLocalFiles(librarySessionPath);
                return new CloudSyncResult
                {
                    Success = true,
                    FilesTransferred = 0,
                    Message = jobs.Count > 0
                        ? (overlayOnly
                            ? "No live autosave files on OneDrive."
                            : mbOnly
                                ? "Manual Backup already current on this laptop."
                            : dbsOnly
                                ? "Announcer DB's already current on this laptop."
                                : "Race files already on this laptop.")
                        : dbsOnly
                            ? "No DB's folder on OneDrive yet."
                            : mbOnly
                                ? "No Manual Backup folder on OneDrive yet."
                            : "OneDrive session had no files (using local library if present)."
                };
            }

            if (downloadQueue.Count > 0)
                status?.Report($"Downloading 0/{downloadQueue.Count}…");
            else if (cloudDeletes.Count > 0)
                status?.Report($"Removing {cloudDeletes.Count} deleted file(s)…");
            var done = 0;
            var removed = 0;
            var removedRels = new List<string>();
            await using var gate = new AdaptiveTransferGate(
                GraphSyncPolicy.DownloadParallelism,
                GraphSyncPolicy.DownloadParallelismFloor);
            var tasks = new List<Task>(downloadQueue.Count + cloudDeletes.Count);
            tasks.AddRange(downloadQueue.Select(async job =>
            {
                await using (await gate.AcquireAsync(budget.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await DownloadFileWithGuardsAsync(job, gate, budget.Token).ConfigureAwait(false);
                        var n = Interlocked.Increment(ref done);
                        status?.Report($"Downloading {n}/{downloadQueue.Count}…");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // One bad file must not abort the pack after retries.
                    }
                }
            }));
            tasks.AddRange(cloudDeletes.Select(async job =>
            {
                await using (await gate.AcquireAsync(budget.Token).ConfigureAwait(false))
                {
                    budget.Token.ThrowIfCancellationRequested();
                    var deleted = await DeleteLibraryFileAsync(
                        job.LocalPath, libraryRoot, graphDriveRoot, budget.Token).ConfigureAwait(false);
                    budget.Token.ThrowIfCancellationRequested();
                    if (!deleted.Success)
                        return;
                    var rel = Path.GetRelativePath(librarySessionPath, job.LocalPath);
                    lock (removedRels)
                    {
                        removedRels.Add(rel);
                        removed++;
                    }
                }
            }));

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (removedRels.Count > 0)
                    SessionCloudFileIndex.Forget(librarySessionPath, removedRels);
                throw;
            }

            if (removedRels.Count > 0)
                SessionCloudFileIndex.Forget(librarySessionPath, removedRels);
            if (fullPack)
                SessionCloudFileIndex.RememberLocalFiles(librarySessionPath);

            var failedDeletes = cloudDeletes.Count - removed;
            var message = downloadQueue.Count == 0
                ? removed > 0
                    ? $"Removed {removed} deleted file(s) from OneDrive."
                    : "Deleted race files are still on OneDrive — checkout again to retry."
                : $"Downloaded {done} of {downloadQueue.Count} file(s) from OneDrive.";
            if (downloadQueue.Count > 0 && removed > 0)
                message += $" Removed {removed} deleted file(s) from OneDrive.";
            if (failedDeletes > 0 && (downloadQueue.Count > 0 || removed > 0))
                message += $" {failedDeletes} deleted file(s) are still on OneDrive — checkout again to retry.";
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = done + removed,
                Message = message
            };
        }
        catch (OperationCanceledException)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Download timed out. Try again on a stronger signal — or checkout with what is already on this laptop."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Graph download failed: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> DownloadSessionRolesAsync(
        IReadOnlyList<string> librarySessionPaths,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };

        var sessions = librarySessionPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (sessions.Count == 0)
            return new CloudSyncResult { Success = true, Message = "No events to check for announcer assignments." };

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.OfficeSessionsBudget);

        try
        {
            status?.Report("Checking announcer assignments…");
            var downloaded = 0;
            var seen = 0;
            await using var gate = new AdaptiveTransferGate(
                GraphSyncPolicy.DownloadParallelism,
                GraphSyncPolicy.DownloadParallelismFloor);

            var tasks = sessions.Select(async session =>
            {
                await using (await gate.AcquireAsync(budget.Token).ConfigureAwait(false))
                {
                    var relative = ToDriveRelative(session, libraryRoot, graphDriveRoot);
                    if (relative is null)
                        return;

                    var cloud = JoinDrivePath(relative, PathService.AppMetaFolderName + "/" + SessionRoleStore.FileName);
                    var local = SessionRoleStore.GetPath(session);
                    try
                    {
                        if (await TryDownloadOptionalFileAsync(cloud, local, budget.Token).ConfigureAwait(false))
                            Interlocked.Increment(ref downloaded);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // One missing assignment must not fail the office list.
                    }

                    // Same pass: tiny race-starts.json for Admin / next checkout seed.
                    try
                    {
                        var startsCloud = JoinDrivePath(
                            relative, PathService.AppMetaFolderName + "/" + RaceStartsStore.FileName);
                        var startsLocal = RaceStartsStore.GetPath(session);
                        if (await TryDownloadOptionalFileAsync(startsCloud, startsLocal, budget.Token)
                                .ConfigureAwait(false))
                            Interlocked.Increment(ref downloaded);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Optional — timers can still add starts on site.
                    }

                    var n = Interlocked.Increment(ref seen);
                    if (n == sessions.Count || n % 8 == 0)
                        status?.Report($"Checking announcer assignments… {n}/{sessions.Count}");
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = downloaded,
                Message = downloaded > 0
                    ? $"Announcer assignments updated ({downloaded})."
                    : "No announcer assignments on OneDrive for these events."
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Announcer assignment check timed out — showing assignments already on this laptop."
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Could not check announcer assignments: " + ex.Message
            };
        }
    }

    public async Task<IReadOnlyList<string>> ListRemoteEventFileNamesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return Array.Empty<string>();

        var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
        if (relative is null)
            return Array.Empty<string>();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.OfficeListBudget);
        try
        {
            var items = await ListChildItemsAsync(relative, budget.Token).ConfigureAwait(false) ?? [];
            return items
                .Where(i => i.IsFile && !string.IsNullOrWhiteSpace(i.Name)
                            && i.Name.EndsWith(".event", StringComparison.OrdinalIgnoreCase))
                .Select(i => i.Name!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public async Task<CloudSyncResult> UploadSessionRolesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Saved on this laptop. Sign in to OneDrive to sync the assignment." };

        var local = SessionRoleStore.GetPath(librarySessionPath);
        if (!File.Exists(local))
            return new CloudSyncResult { Success = false, Message = "No assignment file to upload." };

        var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
        if (relative is null)
            return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };

        try
        {
            var cloud = JoinDrivePath(relative, PathService.AppMetaFolderName + "/" + SessionRoleStore.FileName);
            await UploadFileAsync(local, cloud, cancellationToken).ConfigureAwait(false);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = 1,
                Message = "Assignment saved to OneDrive."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Saved on this laptop, but OneDrive upload failed: " + ex.Message
            };
        }
    }

    public async Task<CloudSyncResult> UploadRaceStartsAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Saved on this laptop. Sign in to OneDrive to sync race starts." };

        var local = RaceStartsStore.GetPath(librarySessionPath);
        if (!File.Exists(local))
            return new CloudSyncResult { Success = false, Message = "No race starts file to upload." };

        var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
        if (relative is null)
            return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };

        try
        {
            var cloud = JoinDrivePath(relative, PathService.AppMetaFolderName + "/" + RaceStartsStore.FileName);
            await UploadFileAsync(local, cloud, cancellationToken).ConfigureAwait(false);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = 1,
                Message = "Race starts saved to OneDrive."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Saved on this laptop, but OneDrive upload failed: " + ex.Message
            };
        }
    }

    public async Task<CloudSyncResult> UploadLiveGunTimesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string gunTimesCsvPath,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Saved on this laptop. Sign in to OneDrive to sync gun times." };

        var startsLocal = RaceStartsStore.GetPath(librarySessionPath);
        if (!File.Exists(startsLocal))
            return new CloudSyncResult { Success = false, Message = "No race starts file to upload." };

        var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
        if (relative is null)
            return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };

        var startsSnap = Path.Combine(Path.GetTempPath(), "s2f-race-starts-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.Copy(startsLocal, startsSnap, overwrite: true);
            var startsCloud = JoinDrivePath(relative, PathService.AppMetaFolderName + "/" + RaceStartsStore.FileName);
            await UploadFileAsync(startsSnap, startsCloud, cancellationToken).ConfigureAwait(false);

            var csvUploaded = false;
            if (!string.IsNullOrWhiteSpace(gunTimesCsvPath) && File.Exists(gunTimesCsvPath))
            {
                var csvCloud = JoinDrivePath(
                    relative, PathService.RunScoreFolderName + "/" + GunTimesCsv.FileName);
                await UploadFileAsync(gunTimesCsvPath, csvCloud, cancellationToken).ConfigureAwait(false);
                csvUploaded = true;
            }

            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = csvUploaded ? 2 : 1,
                RaceStartsUpdated = true,
                GunTimesCsvUpdated = csvUploaded,
                Message = csvUploaded
                    ? "Gun times saved to OneDrive."
                    : "Race starts saved to OneDrive. guntimes.csv was not on this laptop."
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Gun times are on this laptop, but OneDrive upload failed: " + ex.Message
            };
        }
        finally
        {
            try { File.Delete(startsSnap); } catch { /* temp snapshot */ }
        }
    }

    public async Task<CloudSyncResult> DownloadLiveGunTimesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string? activeRunScorePath,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };

        var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
        if (relative is null)
            return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };

        var startsUpdated = false;
        var csvUpdated = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.HttpTimeout);
        try
        {
            var startsCloud = JoinDrivePath(relative, PathService.AppMetaFolderName + "/" + RaceStartsStore.FileName);
            var startsLocal = RaceStartsStore.GetPath(librarySessionPath);
            startsUpdated = await TryDownloadOptionalFileAsync(startsCloud, startsLocal, budget.Token)
                .ConfigureAwait(false);

            var csvCloud = JoinDrivePath(relative, PathService.RunScoreFolderName + "/" + GunTimesCsv.FileName);
            var csvLibrary = Path.Combine(librarySessionPath, PathService.RunScoreFolderName, GunTimesCsv.FileName);
            csvUpdated = await TryDownloadOptionalFileAsync(csvCloud, csvLibrary, budget.Token)
                .ConfigureAwait(false);
            if (csvUpdated && !string.IsNullOrWhiteSpace(activeRunScorePath))
            {
                Directory.CreateDirectory(activeRunScorePath);
                File.Copy(
                    csvLibrary,
                    Path.Combine(activeRunScorePath, GunTimesCsv.FileName),
                    overwrite: true);
            }

            var count = (startsUpdated ? 1 : 0) + (csvUpdated ? 1 : 0);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = count,
                RaceStartsUpdated = startsUpdated,
                GunTimesCsvUpdated = csvUpdated,
                Message = count > 0
                    ? "Gun times refreshed from OneDrive."
                    : "No gun times on OneDrive yet."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A timeout after race-starts.json landed must still count. Checkout uses that flag
            // so it does not apply an older csv over the clocks that just arrived.
            return new CloudSyncResult
            {
                Success = false,
                RaceStartsUpdated = startsUpdated,
                GunTimesCsvUpdated = csvUpdated,
                FilesTransferred = (startsUpdated ? 1 : 0) + (csvUpdated ? 1 : 0),
                Message = ex is OperationCanceledException
                    ? "Gun time download timed out."
                    : "Could not refresh gun times: " + ex.Message
            };
        }
    }

    public async Task<CloudSyncResult> UploadSessionAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? onlyRelativePaths = null)
    {
        if (!_tokens.IsSignedIn)
        {
            // Finish with race files still pending must not look like success (would clear Active).
            if (onlyRelativePaths is { Count: > 0 })
            {
                return new CloudSyncResult
                {
                    Success = false,
                    FailedRelativePaths = NormalizeSessionRels(onlyRelativePaths),
                    Message = "Sign in to OneDrive to upload race files, then tap Finish again."
                };
            }

            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };
        }

        try
        {
            var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
            if (relative is null)
                return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };

            status?.Report("finish:upload");
            var count = 0;
            var raceFailures = 0;
            var eventFailures = 0;
            var plannedRaceFiles = onlyRelativePaths?.Count ?? -1;
            var raceJobsQueued = 0;

            await using var uploadGate = new AdaptiveTransferGate(
                GraphSyncPolicy.UploadParallelism,
                GraphSyncPolicy.UploadParallelismFloor);

            IReadOnlyList<string> failedRels = Array.Empty<string>();
            var oversizeLogs = new List<string>();
            if (onlyRelativePaths is not null)
            {
                // Finish: upload only Active-vs-Library diffs (caller compared before finish:copy).
                // Empty list = no race content changed — still push lock metadata.
                var jobs = new List<UploadJob>();
                var plannedNorm = NormalizeSessionRels(onlyRelativePaths);
                var skippedStaleIgnored = new List<string>();
                var skippedDesignBackups = new List<string>();
                // Oversized daily logs are attempted after race files, on the same Finish
                // budget. Race files over the cap still block and are not attempted.
                foreach (var norm in plannedNorm)
                {
                    var localFile = Path.Combine(librarySessionPath, norm);
                    // A pending path for an ignored-chip file already removed at checkout
                    // must not block Finish. A file RunScore wrote this session still uploads,
                    // including one dated yesterday when Finish runs after midnight.
                    if (GraphSyncPolicy.IsIgnoredChipReadFile(norm) && !File.Exists(localFile))
                    {
                        skippedStaleIgnored.Add(norm);
                        continue;
                    }
                    // Design-screen backup. Pending retries must not keep Finish open for it.
                    if (GraphSyncPolicy.IsEntriesDesignBackup(norm))
                    {
                        skippedDesignBackups.Add(norm);
                        continue;
                    }
                    if (GraphSyncPolicy.IsOversizeRunScoreLog(
                            norm, localFile, GraphSyncPolicy.FinishMaxFileBytes))
                    {
                        oversizeLogs.Add(norm);
                        continue;
                    }

                    if (GraphSyncPolicy.ShouldSkipFile(localFile, GraphSyncPolicy.FinishMaxFileBytes))
                        continue;
                    var cloudRel = norm.Replace('\\', '/');
                    jobs.Add(new UploadJob(
                        localFile,
                        JoinDrivePath(relative, cloudRel),
                        cloudRel.EndsWith(".event", StringComparison.OrdinalIgnoreCase)
                            ? "timing file"
                            : "changed",
                        SessionRelativePath: norm));
                }

                raceJobsQueued = jobs.Count;
                var uploaded = await UploadJobsParallelAsync(
                    jobs, uploadGate, status, cancellationToken).ConfigureAwait(false);
                count += uploaded.Succeeded;
                raceFailures += uploaded.Failed;
                eventFailures += uploaded.EventFailed;

                // Integrity: every planned path must land on OneDrive. Skipped (missing /
                // oversize) or PUT-failed paths stay pending — never report success because
                // sibling files uploaded (would clear Active with cloud still stale).
                var putFailed = new HashSet<string>(
                    uploaded.FailedRelativePaths, StringComparer.OrdinalIgnoreCase);
                var uploadedOk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var job in jobs)
                {
                    if (job.SessionRelativePath is null)
                        continue;
                    if (!putFailed.Contains(job.SessionRelativePath))
                        uploadedOk.Add(job.SessionRelativePath);
                }

                var oversizeLogSet = new HashSet<string>(oversizeLogs, StringComparer.OrdinalIgnoreCase);
                var staleIgnoredSet = new HashSet<string>(skippedStaleIgnored, StringComparer.OrdinalIgnoreCase);
                var designBackupSet = new HashSet<string>(skippedDesignBackups, StringComparer.OrdinalIgnoreCase);
                failedRels = plannedNorm
                    .Where(p => !uploadedOk.Contains(p)
                        && !oversizeLogSet.Contains(p)
                        && !staleIgnoredSet.Contains(p)
                        && !designBackupSet.Contains(p))
                    .ToList();
                if (failedRels.Count > 0)
                {
                    raceFailures = Math.Max(raceFailures, failedRels.Count);
                    eventFailures = Math.Max(
                        eventFailures,
                        failedRels.Count(p => p.EndsWith(".event", StringComparison.OrdinalIgnoreCase)));
                }
            }
            else
            {
                // Full scoped tree — reserved for callers that did not pre-diff.
                var runScore = Path.Combine(librarySessionPath, PathService.RunScoreFolderName);
                if (Directory.Exists(runScore))
                {
                    count += await UploadTreeAsync(
                        runScore,
                        JoinDrivePath(relative, PathService.RunScoreFolderName),
                        GraphSyncPolicy.FinishMaxFileBytes,
                        status,
                        cancellationToken,
                        uploadGate,
                        progressLabel: "RUNSCORE").ConfigureAwait(false);
                }

                var dbs = Path.Combine(librarySessionPath, SharedFolderLinkService.DbsFolderName);
                if (Directory.Exists(dbs) && !IsReparsePoint(dbs))
                {
                    count += await UploadTreeAsync(
                        dbs,
                        JoinDrivePath(relative, SharedFolderLinkService.DbsFolderName),
                        GraphSyncPolicy.FinishMaxFileBytes,
                        status,
                        cancellationToken,
                        uploadGate,
                        progressLabel: "DB's").ConfigureAwait(false);
                }

                var eventJobs = new List<UploadJob>();
                if (Directory.Exists(librarySessionPath))
                {
                    foreach (var eventFile in Directory.EnumerateFiles(librarySessionPath, "*.event"))
                    {
                        if (GraphSyncPolicy.ShouldSkipFile(eventFile, GraphSyncPolicy.FinishMaxFileBytes))
                            continue;
                        eventJobs.Add(new UploadJob(
                            eventFile,
                            JoinDrivePath(relative, Path.GetFileName(eventFile)!),
                            "timing file"));
                    }
                }

                var eventResult = await UploadJobsParallelAsync(
                    eventJobs, uploadGate, status, cancellationToken).ConfigureAwait(false);
                count += eventResult.Succeeded;
                eventFailures += eventResult.EventFailed;
            }

            // Full-tree callers (new event publish): push lock metadata here.
            // Finish passes onlyRelativePaths — CheckinAsync releases locally then uploads
            // Released via UploadCheckoutLockAsync (avoids Active-then-Released double PUT).
            if (onlyRelativePaths is null)
            {
                count += await UploadLockMetadataAsync(
                    librarySessionPath,
                    relative,
                    status,
                    cancellationToken).ConfigureAwait(false);
            }

            if (plannedRaceFiles == 0)
            {
                return new CloudSyncResult
                {
                    Success = true,
                    FilesTransferred = count,
                    Message = count > 0
                        ? $"No race file changes — uploaded {count} lock file(s)."
                        : "No race file changes to upload."
                };
            }

            // Planned race paths existed but every required file was missing/too large/temp.
            // Oversized RunScore logs are not in this set — they are attempted below.
            if (onlyRelativePaths is not null && raceJobsQueued == 0 && failedRels.Count > 0)
            {
                return new CloudSyncResult
                {
                    Success = false,
                    FailedRelativePaths = failedRels,
                    Message =
                        "Race files to upload were missing or too large for Finish. "
                        + "Tap Finish again when the pack is ready, or ask setup for help."
                };
            }

            if (eventFailures > 0 || raceFailures > 0 || failedRels.Count > 0)
            {
                var kind = eventFailures > 0
                    ? "the Timing & Scoring .event file failed"
                    : $"{Math.Max(raceFailures, failedRels.Count)} changed file(s) failed";
                var which = FormatFailedRelHint(failedRels);
                return new CloudSyncResult
                {
                    Success = false,
                    FilesTransferred = Math.Max(0, raceJobsQueued - failedRels.Count),
                    FailedRelativePaths = failedRels,
                    Message =
                        $"Uploaded {Math.Max(0, raceJobsQueued - failedRels.Count)} race file(s), but {kind}. "
                        + which
                        + "Tap Finish again when signal improves."
                };
            }

            var skippedNote = await TryUploadOversizeLogsAsync(
                oversizeLogs,
                librarySessionPath,
                relative,
                uploadGate,
                status,
                cancellationToken).ConfigureAwait(false);
            if (skippedNote.Uploaded > 0)
                count += skippedNote.Uploaded;
            if (skippedNote.Failed.Count > 0)
            {
                var which = FormatFailedRelHint(skippedNote.Failed);
                return new CloudSyncResult
                {
                    Success = false,
                    FilesTransferred = count,
                    FailedRelativePaths = skippedNote.Failed,
                    Message =
                        $"Uploaded {count} race file(s), but {skippedNote.Failed.Count} changed file(s) failed. "
                        + which
                        + "Tap Finish again when signal improves."
                };
            }

            // New-event publish (full tree). Record what this laptop sent so a later local
            // delete is removed from OneDrive on the next checkout instead of downloaded back.
            if (onlyRelativePaths is null)
                SessionCloudFileIndex.RememberLocalFiles(librarySessionPath);

            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = count,
                SkippedNote = skippedNote.LeftLocalNote,
                Message = count > 0
                    ? $"Uploaded {count} file(s) to OneDrive."
                    : "No race file changes to upload."
            };
        }
        catch (OperationCanceledException)
        {
            // Let CheckinAsync map budget timeout → RetainActive + full pending set.
            throw;
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                FailedRelativePaths = onlyRelativePaths is { Count: > 0 }
                    ? NormalizeSessionRels(onlyRelativePaths)
                    : Array.Empty<string>(),
                Message = "Graph upload failed: " + ex.Message
            };
        }
    }

    private static IReadOnlyList<string> NormalizeSessionRels(IReadOnlyList<string> relativePaths)
    {
        return relativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Short path list for Finish partial-fail dialogs (e.g. Manual Backup Prior).</summary>
    private static string FormatFailedRelHint(IReadOnlyList<string> failedRels)
    {
        if (failedRels.Count == 0)
            return "";
        var shown = failedRels
            .Take(3)
            .Select(p => p.Replace('\\', '/'))
            .ToList();
        var suffix = failedRels.Count > shown.Count
            ? $" (+{failedRels.Count - shown.Count} more)"
            : "";
        return "Failed: " + string.Join(", ", shown) + suffix + ". ";
    }

    /// <summary>
    /// Upload RunScore logs over <see cref="GraphSyncPolicy.FinishMaxFileBytes"/> after race
    /// files. Uses the Finish cancellation budget already on <paramref name="cancellationToken"/>.
    /// A budget timeout leaves the log local. Any other failure stays pending so Finish can retry.
    /// </summary>
    private async Task<OversizeLogUpload> TryUploadOversizeLogsAsync(
        IReadOnlyList<string> oversizeLogs,
        string librarySessionPath,
        string sessionCloudPath,
        AdaptiveTransferGate uploadGate,
        IProgress<string>? status,
        CancellationToken cancellationToken)
    {
        if (oversizeLogs.Count == 0)
            return new OversizeLogUpload(0, Array.Empty<string>(), null);

        var jobs = new List<UploadJob>();
        foreach (var norm in oversizeLogs)
        {
            var localFile = Path.Combine(librarySessionPath, norm);
            if (!File.Exists(localFile))
                continue;
            var name = Path.GetFileName(localFile);
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith('~'))
                continue;
            var cloudRel = norm.Replace('\\', '/');
            jobs.Add(new UploadJob(localFile, JoinDrivePath(sessionCloudPath, cloudRel), "changed", norm));
        }

        if (jobs.Count == 0)
            return new OversizeLogUpload(0, Array.Empty<string>(), null);

        try
        {
            var uploaded = await UploadJobsParallelAsync(jobs, uploadGate, status, cancellationToken)
                .ConfigureAwait(false);
            var failed = uploaded.FailedRelativePaths.Count > 0
                ? (IReadOnlyList<string>)uploaded.FailedRelativePaths
                : uploaded.Failed > 0
                    ? oversizeLogs
                    : Array.Empty<string>();
            return new OversizeLogUpload(uploaded.Succeeded, failed, null);
        }
        catch (OperationCanceledException)
        {
            return new OversizeLogUpload(0, Array.Empty<string>(), FormatLogLeftLocalNote(oversizeLogs));
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            return new OversizeLogUpload(0, Array.Empty<string>(), FormatLogLeftLocalNote(oversizeLogs));
        }
    }

    private readonly record struct OversizeLogUpload(
        int Uploaded,
        IReadOnlyList<string> Failed,
        string? LeftLocalNote);

    /// <summary>Done-dialog note when a daily log did not finish inside the Finish budget.</summary>
    private static string FormatLogLeftLocalNote(IReadOnlyList<string> oversizeLogs)
    {
        var shown = oversizeLogs
            .Take(3)
            .Select(p => Path.GetFileName(p.Replace('/', Path.DirectorySeparatorChar)))
            .ToList();
        var suffix = oversizeLogs.Count > shown.Count
            ? $" (+{oversizeLogs.Count - shown.Count} more)"
            : "";
        var names = string.Join(", ", shown) + suffix;
        var one = shown.Count == 1 && suffix.Length == 0;
        return names + (one
            ? " did not finish uploading in time, so it stayed on this laptop."
            : " did not finish uploading in time, so they stayed on this laptop.");
    }

    private async Task<int> UploadLockMetadataAsync(
        string librarySessionPath,
        string sessionCloudPath,
        IProgress<string>? status,
        CancellationToken cancellationToken)
    {
        var meta = Path.Combine(librarySessionPath, PathService.AppMetaFolderName);
        if (!Directory.Exists(meta))
            return 0;

        var count = 0;
        foreach (var name in new[] { "_checkout.json", "_checkout_history.jsonl" })
        {
            var local = Path.Combine(meta, name);
            if (!File.Exists(local))
                continue;
            try
            {
                await UploadFileAsync(
                        local,
                        JoinDrivePath(sessionCloudPath, PathService.AppMetaFolderName + "/" + name),
                        cancellationToken)
                    .ConfigureAwait(false);
                count++;
            }
            catch
            {
                // Lock upload failure is surfaced via overall Finish retry if nothing else uploaded.
            }
        }

        return count;
    }

    public async Task<CloudSyncResult> UploadCheckoutLockAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };

        try
        {
            var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
            if (relative is null)
            {
                RaceDayTrace.Write($"lock upload failed session={librarySessionPath} error=outside-library-root");
                return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };
            }

            var count = await UploadLockMetadataAsync(librarySessionPath, relative, status: null, cancellationToken)
                .ConfigureAwait(false);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = count,
                Message = count > 0 ? $"Uploaded {count} lock file(s)." : "No lock files to upload."
            };
        }
        catch (Exception ex)
        {
            RaceDayTrace.Write($"lock upload failed session={librarySessionPath} error={ex.GetType().Name}: {ex.Message}");
            return new CloudSyncResult { Success = false, Message = "Lock upload failed: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> DownloadCheckoutLockAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };

        try
        {
            var relative = ToDriveRelative(librarySessionPath, libraryRoot, graphDriveRoot);
            if (relative is null)
            {
                RaceDayTrace.Write($"lock download failed session={librarySessionPath} error=outside-library-root");
                return new CloudSyncResult { Success = false, Message = "Session path is outside LibraryRoot." };
            }

            var cloud = JoinDrivePath(relative, PathService.AppMetaFolderName + "/_checkout.json");
            var local = new PathService().GetLockPath(librarySessionPath);
            var got = await TryDownloadOptionalFileAsync(cloud, local, cancellationToken).ConfigureAwait(false);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = got ? 1 : 0,
                Message = got ? "Checkout lock refreshed from OneDrive." : "No checkout lock on OneDrive."
            };
        }
        catch (OperationCanceledException)
        {
            RaceDayTrace.Write($"lock download canceled session={librarySessionPath}");
            throw;
        }
        catch (Exception ex)
        {
            RaceDayTrace.Write($"lock download failed session={librarySessionPath} error={ex.GetType().Name}: {ex.Message}");
            return new CloudSyncResult { Success = false, Message = "Lock download failed: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> UploadFolderAsync(
        string localFolderPath,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn || !Directory.Exists(localFolderPath))
            return new CloudSyncResult { Success = true, Message = "Nothing to upload." };

        try
        {
            var relative = ToDriveRelative(localFolderPath, libraryRoot, graphDriveRoot);
            if (relative is null)
                return new CloudSyncResult { Success = false, Message = "Folder path is outside LibraryRoot." };

            await using var gate = new AdaptiveTransferGate(
                GraphSyncPolicy.UploadParallelism,
                GraphSyncPolicy.UploadParallelismFloor);
            var count = await UploadTreeAsync(
                    localFolderPath,
                    relative,
                    GraphSyncPolicy.MidRaceMaxFileBytes,
                    status,
                    cancellationToken,
                    gate)
                .ConfigureAwait(false);
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = count,
                Message = $"Uploaded {count} file(s)."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Graph folder upload failed: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> UploadLocalFilesAsync(
        IReadOnlyList<string> localFilePaths,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn || localFilePaths.Count == 0)
            return new CloudSyncResult { Success = true, Message = "Nothing to upload." };

        try
        {
            var jobs = new List<UploadJob>();
            foreach (var local in localFilePaths)
            {
                if (string.IsNullOrWhiteSpace(local) || !File.Exists(local))
                    continue;
                if (GraphSyncPolicy.IsEntriesDesignBackup(local))
                    continue;
                if (GraphSyncPolicy.ShouldSkipFile(local, GraphSyncPolicy.MidRaceMaxFileBytes))
                    continue;
                var cloudRel = ToDriveRelative(local, libraryRoot, graphDriveRoot);
                if (cloudRel is null)
                    continue;
                jobs.Add(new UploadJob(local, cloudRel, "mid-race", SessionRelativePath: local));
            }

            if (jobs.Count == 0)
            {
                // Do not report success when callers passed real files that were all filtered
                // (size / path) — AutosaveMirrorService would clear pending and never retry.
                var anyStillOnDisk = localFilePaths.Any(p =>
                    !string.IsNullOrWhiteSpace(p)
                    && File.Exists(p)
                    && !GraphSyncPolicy.IsEntriesDesignBackup(p));
                return new CloudSyncResult
                {
                    Success = !anyStillOnDisk,
                    Message = anyStillOnDisk
                        ? "Mid-race files were skipped (size/path) — will retry."
                        : "No mid-race files to upload."
                };
            }

            await using var gate = new AdaptiveTransferGate(
                GraphSyncPolicy.UploadParallelism,
                GraphSyncPolicy.UploadParallelismFloor);
            var result = await UploadJobsParallelAsync(jobs, gate, status: null, cancellationToken)
                .ConfigureAwait(false);
            // Partial failure must not look like success — AutosaveMirrorService retries pending paths.
            return new CloudSyncResult
            {
                Success = result.Failed == 0,
                FilesTransferred = result.Succeeded,
                Message = result.Failed == 0
                    ? $"Uploaded {result.Succeeded} mid-race file(s)."
                    : $"Uploaded {result.Succeeded}; {result.Failed} mid-race file(s) failed — will retry."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Mid-race upload failed: " + ex.Message };
        }
    }

    /// <summary>
    /// Soft-delete one Library file on Graph by local path (Manual Backup Prior archive).
    /// Missing remote is success. Does not require the local file to still exist.
    /// </summary>
    public async Task<CloudSyncResult> DeleteLibraryFileAsync(
        string localFilePath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };
        if (string.IsNullOrWhiteSpace(localFilePath))
            return new CloudSyncResult { Success = false, Message = "No file path." };

        try
        {
            var relative = ToDriveRelative(localFilePath, libraryRoot, graphDriveRoot);
            if (relative is null)
                return new CloudSyncResult { Success = false, Message = "Path outside LibraryRoot." };

            var url = ItemPathUrl(relative);
            if (!url.EndsWith(':'))
                url += ":";
            using var req = await CreateRequestAsync(HttpMethod.Delete, url, cancellationToken)
                .ConfigureAwait(false);
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new CloudSyncResult { Success = true, Message = "Deleted." };

            return new CloudSyncResult
            {
                Success = false,
                Message = "Graph delete failed: " + (int)resp.StatusCode
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Graph delete failed: " + ex.Message };
        }
    }

    /// <summary>
    /// Rename one drive item in place. Same folder, new file name. Does not upload bytes.
    /// </summary>
    public async Task<CloudSyncResult> RenameLibraryFileAsync(
        string localFilePath,
        string newFileName,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = false, Message = "Graph not signed in." };
        if (string.IsNullOrWhiteSpace(localFilePath) || string.IsNullOrWhiteSpace(newFileName))
            return new CloudSyncResult { Success = false, Message = "No file to rename." };
        if (newFileName.IndexOfAny(new[] { '/', '\\' }) >= 0)
            return new CloudSyncResult { Success = false, Message = "Listing rename must stay in the same folder." };

        try
        {
            var relative = ToDriveRelative(localFilePath, libraryRoot, graphDriveRoot);
            if (relative is null)
                return new CloudSyncResult { Success = false, Message = "Path outside LibraryRoot." };

            var url = ItemPathUrl(relative);
            if (!url.EndsWith(':'))
                url += ":";
            var body = "{\"name\":" + JsonSerializer.Serialize(newFileName)
                + ",\"@microsoft.graph.conflictBehavior\":\"fail\"}";
            using var req = await CreateRequestAsync(new HttpMethod("PATCH"), url, cancellationToken)
                .ConfigureAwait(false);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                return new CloudSyncResult { Success = true, Message = "Renamed." };

            return new CloudSyncResult
            {
                Success = false,
                Message = "Graph rename failed: " + (int)resp.StatusCode
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Graph rename failed: " + ex.Message };
        }
    }

    /// <inheritdoc />
    public async Task<CloudSyncResult> AppendManualBackupTapsAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string location,
        string deviceId,
        string displayName,
        IReadOnlyList<ManualBackupTap> taps,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in — taps saved on this laptop." };
        if (taps is null || taps.Count == 0)
            return new CloudSyncResult { Success = true, Message = "No taps to append.", FilesTransferred = 0 };

        var batch = taps
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Bib) && !string.IsNullOrWhiteSpace(t.Id))
            .Take(ManualBackupStore.MaxBatch)
            .ToList();
        if (batch.Count == 0)
            return new CloudSyncResult { Success = true, Message = "No taps to append.", FilesTransferred = 0 };

        try
        {
            var store = new ManualBackupStore();
            // Ensure local device.json exists (do not reset PlayCursor) then publish it once.
            store.LoadOrCreateDevice(librarySessionPath, location, deviceId, displayName);
            var deviceLocal = Path.Combine(
                store.GetDeviceDir(librarySessionPath, location, deviceId),
                ManualBackupStore.DeviceFileName);
            if (File.Exists(deviceLocal))
            {
                await UploadLocalFilesAsync(
                        new[] { deviceLocal },
                        libraryRoot,
                        graphDriveRoot,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var currentLocal = Path.Combine(
                store.GetDeviceDir(librarySessionPath, location, deviceId),
                ManualBackupStore.CurrentFileName);
            var cloudPath = ToDriveRelative(currentLocal, libraryRoot, graphDriveRoot);
            if (string.IsNullOrWhiteSpace(cloudPath))
                return new CloudSyncResult { Success = false, Message = "Manual Backup path outside LibraryRoot." };

            var parent = cloudPath.Contains('/')
                ? cloudPath[..cloudPath.LastIndexOf('/')]
                : "";
            if (!string.IsNullOrEmpty(parent))
                await EnsureRemoteFolderChainAsync(parent, cancellationToken).ConfigureAwait(false);

            var gate = MbPathLocks.GetOrAdd(cloudPath, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // OneDrive personal can return a stale GET right after PUT — verify every id.
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var existingText = await TryGetDriveTextAsync(cloudPath, cancellationToken)
                        .ConfigureAwait(false);
                    var existing = ManualBackupJsonl.Parse(existingText);
                    var merged = ManualBackupJsonl.MergeIncoming(existing, batch, out var added);
                    if (added.Count == 0)
                    {
                        return new CloudSyncResult
                        {
                            Success = true,
                            FilesTransferred = 0,
                            Message = "Taps already on OneDrive."
                        };
                    }

                    var intendedIds = merged.Select(t => t.Id).ToList();
                    await PutDriveTextAsync(
                            cloudPath,
                            ManualBackupJsonl.Serialize(merged),
                            cancellationToken)
                        .ConfigureAwait(false);

                    var verified = ManualBackupJsonl.Parse(
                        await TryGetDriveTextAsync(cloudPath, cancellationToken).ConfigureAwait(false));
                    if (ManualBackupJsonl.TapsHaveIds(verified, intendedIds))
                    {
                        return new CloudSyncResult
                        {
                            Success = true,
                            FilesTransferred = 1,
                            Message = $"Appended {added.Count} tap(s) to Manual Backup."
                        };
                    }

                    await Task.Delay(40 + attempt * 60, cancellationToken).ConfigureAwait(false);
                }

                return new CloudSyncResult
                {
                    Success = false,
                    Message = "Could not confirm Manual Backup tap sync to OneDrive. Will retry."
                };
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Manual Backup Graph append failed: " + ex.Message
            };
        }
    }

    private async Task<string> TryGetDriveTextAsync(string cloudPath, CancellationToken cancellationToken)
    {
        var url = ItemPathUrl(cloudPath, "content");
        using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return "";
        if ((int)resp.StatusCode is 429 or 503)
        {
            var retryAfter = ParseRetryAfter(resp);
            throw new HttpRequestException(
                $"Graph throttled ({(int)resp.StatusCode}).",
                null,
                resp.StatusCode)
            {
                Data = { ["RetryAfter"] = retryAfter }
            };
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PutDriveTextAsync(string cloudPath, string text, CancellationToken cancellationToken)
    {
        var url = ItemPathUrl(cloudPath, "content");
        using var req = await CreateRequestAsync(HttpMethod.Put, url, cancellationToken).ConfigureAwait(false);
        req.Content = new StringContent(text ?? "", Encoding.UTF8);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if ((int)resp.StatusCode is 429 or 503)
        {
            var retryAfter = ParseRetryAfter(resp);
            throw new HttpRequestException(
                $"Graph throttled upload ({(int)resp.StatusCode}).",
                null,
                resp.StatusCode)
            {
                Data = { ["RetryAfter"] = retryAfter }
            };
        }

        resp.EnsureSuccessStatusCode();
    }

    public async Task<CloudSyncResult> ClearRemoteFolderAsync(
        string localFolderPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = true, Message = "Graph not signed in." };

        try
        {
            var relative = ToDriveRelative(localFolderPath, libraryRoot, graphDriveRoot);
            if (relative is null)
                return new CloudSyncResult { Success = true, Message = "Path outside library — skipped." };

            // Bound clear so Finish cannot sit on "clearing autosave" while Graph hangs.
            // Prefer one folder DELETE (fast) — child-by-child was N Graph calls for a full RUNSCORE mirror.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(GraphSyncPolicy.RemoteClearBudget);
            await DeleteRemoteFolderAsync(relative, timeout.Token).ConfigureAwait(false);
            return new CloudSyncResult { Success = true, Message = "Remote folder cleared." };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CloudSyncResult { Success = true, Message = "Remote autosave clear timed out — continuing Finish." };
        }
        catch (Exception ex)
        {
            // Non-fatal for Finish — local clear already ran.
            return new CloudSyncResult { Success = true, Message = "Remote clear skipped: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> MoveOfficeItemToPastRacesAsync(
        string libraryRoot,
        string graphDriveRoot,
        string officeName,
        string itemFolderName,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." };

        if (string.IsNullOrWhiteSpace(libraryRoot)
            || string.IsNullOrWhiteSpace(officeName)
            || string.IsNullOrWhiteSpace(itemFolderName))
        {
            return new CloudSyncResult { Success = false, Message = "Office and event folder are required." };
        }

        if (string.Equals(officeName, EventBuilderService.PastRacesFolderName, StringComparison.OrdinalIgnoreCase)
            || !EventBuilderService.DestinationOffices.Contains(officeName, StringComparer.OrdinalIgnoreCase))
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = $"“{officeName}” is not a live office that can be archived."
            };
        }

        var itemName = itemFolderName.Trim().Trim('/', '\\');
        var year = PastRacesArchivePaths.ResolveArchiveYear(itemName);
        var destYearRel = PastRacesArchivePaths.DestinationYearRelative(officeName, year);
        var destItemRel = PastRacesArchivePaths.DestinationItemRelative(officeName, year, itemName);
        var rootPath = NormalizeDrivePath(graphDriveRoot);
        var sourceCloud = JoinDrivePath(rootPath, JoinDrivePath(officeName, itemName));
        var destYearCloud = JoinDrivePath(rootPath, destYearRel);
        var destItemCloud = JoinDrivePath(rootPath, destItemRel);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.MoveToPastRacesBudget);

        try
        {
            status?.Report($"Checking {officeName} / {itemName}…");
            if (!await FolderExistsAsync(sourceCloud, budget.Token).ConfigureAwait(false))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"“{officeName}/{itemName}” was not found on OneDrive."
                };
            }

            if (await FolderExistsAsync(destItemCloud, budget.Token).ConfigureAwait(false))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"Already exists in Past Races:\n{destItemRel.Replace('/', Path.DirectorySeparatorChar)}"
                };
            }

            status?.Report("Preparing Past Races folders…");
            await EnsureRemoteFolderChainAsync(destYearCloud, budget.Token).ConfigureAwait(false);

            status?.Report($"Moving to Past Races / {year}…");
            var sourceId = await GetDriveItemIdAsync(sourceCloud, budget.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(sourceId))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"Could not resolve OneDrive id for “{officeName}/{itemName}”."
                };
            }

            var destParentId = await GetDriveItemIdAsync(destYearCloud, budget.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(destParentId))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = $"Could not resolve Past Races year folder “{destYearRel}”."
                };
            }

            await MoveRemoteItemByIdAsync(sourceId, destParentId, budget.Token).ConfigureAwait(false);

            status?.Report("Updating local Library…");
            var sourceLocal = Path.Combine(libraryRoot, officeName, itemName);
            var destLocal = Path.Combine(
                libraryRoot,
                destItemRel.Replace('/', Path.DirectorySeparatorChar));
            // Cloud is authoritative after Graph move — relocate local tree (or delete leftovers).
            // Do not nest RefreshOfficeSessionsAsync here (would re-walk the office under this budget).
            TryMoveLocalLibraryFolder(sourceLocal, destLocal);
            RemoveLocalArchiveSourceIfStillPresent(sourceLocal);

            var destParent = Path.GetDirectoryName(destLocal);
            if (!string.IsNullOrEmpty(destParent))
                Directory.CreateDirectory(destParent);
            if (!Directory.Exists(destLocal))
                Directory.CreateDirectory(destLocal);

            return new CloudSyncResult
            {
                Success = true,
                Message = $"Moved “{itemName}” to Past Races ({year}).",
                FilesTransferred = 1
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Move timed out (weak signal). Check OneDrive — the folder may already be in Past Races — then Refresh Events."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult { Success = false, Message = "Move to Past Races failed: " + ex.Message };
        }
    }

    public async Task<CloudSyncResult> SyncRunScoreVendorSecretsAsync(
        string graphDriveRoot,
        CancellationToken cancellationToken = default)
    {
        if (!_tokens.IsSignedIn)
            return new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." };

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GraphSyncPolicy.VendorSecretsBudget);

        try
        {
            var rootPath = NormalizeDrivePath(graphDriveRoot);
            var cloudPath = JoinDrivePath(rootPath, RunScoreVendorSecretsStore.CloudRelativePath);
            var url = ItemPathUrl(cloudPath, "content");
            using var req = await CreateRequestAsync(HttpMethod.Get, url, budget.Token).ConfigureAwait(false);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = "Vendor secrets file not found on OneDrive (._s2f/runscore-vendor-secrets.json)."
                };
            }

            if ((int)resp.StatusCode is 429 or 503)
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = "Vendor secrets download throttled — using local cache if present."
                };
            }

            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
            if (!RunScoreVendorSecrets.TryParse(json, out var secrets, out var parseError))
            {
                return new CloudSyncResult
                {
                    Success = false,
                    Message = "Invalid vendor secrets JSON on OneDrive: " + (parseError ?? "unknown")
                };
            }

            new RunScoreVendorSecretsStore().Save(secrets);
            var parts = new List<string>();
            if (secrets.HasAnyCompletePair)
                parts.Add("vendor credentials");
            if (secrets.HasLicense)
                parts.Add("license");
            if (secrets.HasRunSignUpApiCaller)
                parts.Add("RunSignUp API caller");
            return new CloudSyncResult
            {
                Success = true,
                FilesTransferred = 1,
                Message = parts.Count > 0
                    ? "RunScore " + string.Join(" + ", parts) + " updated from OneDrive."
                    : "Vendor secrets file downloaded (no complete login/password pairs or license yet)."
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Vendor secrets download timed out — using local cache if present."
            };
        }
        catch (Exception ex)
        {
            return new CloudSyncResult
            {
                Success = false,
                Message = "Could not download vendor secrets: " + ex.Message
            };
        }
    }

    private async Task EnsureRemoteFolderChainAsync(string driveFolderPath, CancellationToken cancellationToken)
    {
        var parts = driveFolderPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var built = "";
        foreach (var part in parts)
        {
            var parent = built;
            built = string.IsNullOrEmpty(built) ? part : built + "/" + part;
            if (await FolderExistsAsync(built, cancellationToken).ConfigureAwait(false))
                continue;
            await CreateRemoteFolderAsync(parent, part, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CreateRemoteFolderAsync(
        string parentDrivePath,
        string folderName,
        CancellationToken cancellationToken)
    {
        var url = string.IsNullOrEmpty(parentDrivePath)
            ? $"{GraphRoot}/me/drive/root/children"
            : ItemPathUrl(parentDrivePath, "children");
        var body =
            "{\"name\":" + JsonSerializer.Serialize(folderName)
            + ",\"folder\":{},\"@microsoft.graph.conflictBehavior\":\"fail\"}";
        using var req = await CreateRequestAsync(HttpMethod.Post, url, cancellationToken).ConfigureAwait(false);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
            return;
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Could not create “{folderName}” ({(int)resp.StatusCode}): {TrimGraphError(err)}");
        }
    }

    private async Task<string?> GetDriveItemIdAsync(string drivePath, CancellationToken cancellationToken)
    {
        // Trailing ':' before query — same path-addressed form as DELETE.
        var url = ItemPathUrl(drivePath);
        if (!url.EndsWith(':'))
            url += ":";
        url += "?$select=id,folder";
        using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var item = await JsonSerializer.DeserializeAsync<GraphDriveItem>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
        return item?.Id;
    }

    private async Task MoveRemoteItemByIdAsync(
        string itemId,
        string newParentId,
        CancellationToken cancellationToken)
    {
        var url = $"{GraphRoot}/me/drive/items/{Uri.EscapeDataString(itemId)}";
        var body = "{\"parentReference\":{\"id\":" + JsonSerializer.Serialize(newParentId) + "}}";
        using var req = await CreateRequestAsync(new HttpMethod("PATCH"), url, cancellationToken)
            .ConfigureAwait(false);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Graph move failed ({(int)resp.StatusCode}): {TrimGraphError(err)}");
        }
    }

    private static void TryMoveLocalLibraryFolder(string sourceLocal, string destLocal)
    {
        if (!Directory.Exists(sourceLocal))
            return;

        var destParent = Path.GetDirectoryName(destLocal);
        if (!string.IsNullOrEmpty(destParent))
            Directory.CreateDirectory(destParent);

        if (Directory.Exists(destLocal))
        {
            try
            {
                // Empty / placeholder dest from a prior browse — replace so Move can land.
                if (!Directory.EnumerateFileSystemEntries(destLocal).Any())
                    Directory.Delete(destLocal, recursive: false);
                else
                    return;
            }
            catch
            {
                return;
            }
        }

        try
        {
            Directory.Move(sourceLocal, destLocal);
        }
        catch
        {
            // Fall through to RemoveLocalArchiveSourceIfStillPresent.
        }
    }

    private static void RemoveLocalArchiveSourceIfStillPresent(string sourceLocal)
    {
        if (!Directory.Exists(sourceLocal))
            return;

        try
        {
            Directory.Delete(sourceLocal, recursive: true);
        }
        catch
        {
            // Locked / in use — next office Refresh Events will prune after Graph index.
        }
    }

    private static string TrimGraphError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "unknown error";
        var t = body.Trim();
        return t.Length <= 240 ? t : t[..240] + "…";
    }

    private async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        var token = await _tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("No Graph access token. Sign in to OneDrive.");
        return token;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        string url,
        CancellationToken cancellationToken)
    {
        var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private static string ItemPathUrl(string drivePath, string? suffix = null)
    {
        if (string.IsNullOrEmpty(drivePath))
        {
            return string.IsNullOrEmpty(suffix)
                ? $"{GraphRoot}/me/drive/root"
                : $"{GraphRoot}/me/drive/root/{suffix.TrimStart('/')}";
        }

        var encoded = EncodeDrivePath(drivePath);
        return string.IsNullOrEmpty(suffix)
            ? $"{GraphRoot}/me/drive/root:/{encoded}"
            : $"{GraphRoot}/me/drive/root:/{encoded}:/{suffix.TrimStart('/')}";
    }

    private static string EncodeDrivePath(string path) =>
        string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    private async Task<(int Created, int Pruned, int RemoteCount)> SyncOfficeSessionPlaceholdersAsync(
        string officeLocal,
        string officeCloud,
        string? protectSessionPath,
        CancellationToken cancellationToken)
    {
        var index = await IndexOfficeRemoteAsync(officeCloud, cancellationToken).ConfigureAwait(false);
        var created = 0;
        foreach (var sessionRel in index.SessionRelativePaths)
        {
            var localSession = Path.Combine(officeLocal, sessionRel.Replace('/', Path.DirectorySeparatorChar));
            var runScore = Path.Combine(localSession, PathService.RunScoreFolderName);
            if (!Directory.Exists(runScore))
            {
                Directory.CreateDirectory(runScore);
                created++;
            }
        }

        // Only after a complete remote enumeration (cancellation throws before here).
        // If remote is empty, still prune orphans (office verified to exist by caller) —
        // e.g. every event was moved to Past Races. Session prune can delete an empty parent;
        // recreate Race Group folders after that so an empty group on OneDrive stays local.
        var pruned = LibrarySessionCache.PruneSessionsNotOnRemote(
            officeLocal, index.SessionRelativePaths, protectSessionPath);
        pruned += LibrarySessionCache.PruneEmptyImmediateFoldersNotOnRemote(
            officeLocal, index.TopLevelFolderNames, protectSessionPath);

        // Empty Race Group: folder exists on OneDrive with no race inside. Do not invent RUNSCORE
        // or it would show up as a flat race. The admin list reads the bare folder.
        foreach (var groupName in index.EmptyRaceGroupNames)
        {
            var localGroup = Path.Combine(officeLocal, groupName);
            if (!Directory.Exists(localGroup))
                Directory.CreateDirectory(localGroup);
        }

        return (created, pruned, index.SessionRelativePaths.Count);
    }

    private sealed class OfficeRemoteIndex
    {
        public HashSet<string> SessionRelativePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> EmptyRaceGroupNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TopLevelFolderNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One office: session leaves (contain RUNSCORE) and top-level folders that contain none.
    /// Same children lists as before — an empty Race Group is the folder whose walk finds no race.
    /// </summary>
    private async Task<OfficeRemoteIndex> IndexOfficeRemoteAsync(
        string officeCloud,
        CancellationToken cancellationToken)
    {
        var index = new OfficeRemoteIndex();
        var children = await ListChildItemsAsync(officeCloud, cancellationToken).ConfigureAwait(false) ?? [];
        foreach (var child in children.Where(c => c.IsFolder && !string.IsNullOrWhiteSpace(c.Name)))
        {
            var name = child.Name!;
            index.TopLevelFolderNames.Add(name);
            if (IsSkippedRemoteRaceFolder(name))
                continue;
            await WalkRemoteRaceFolderAsync(officeCloud, name, index, cancellationToken).ConfigureAwait(false);
        }

        return index;
    }

    private async Task WalkRemoteRaceFolderAsync(
        string officeCloud,
        string relativeUnderOffice,
        OfficeRemoteIndex index,
        CancellationToken cancellationToken)
    {
        var cloudPath = JoinDrivePath(officeCloud, relativeUnderOffice);
        var children = await ListChildItemsAsync(cloudPath, cancellationToken).ConfigureAwait(false) ?? [];

        if (children.Any(c =>
                c.IsFolder
                && string.Equals(c.Name, PathService.RunScoreFolderName, StringComparison.OrdinalIgnoreCase)))
        {
            index.SessionRelativePaths.Add(relativeUnderOffice.Replace('\\', '/').Trim('/'));
            return;
        }

        foreach (var child in children.Where(c => c.IsFolder && !string.IsNullOrWhiteSpace(c.Name)))
        {
            var name = child.Name!;
            if (IsSkippedRemoteRaceFolder(name))
                continue;

            var nextRel = relativeUnderOffice.Replace('\\', '/').Trim('/') + "/" + name;
            await WalkRemoteRaceFolderAsync(officeCloud, nextRel, index, cancellationToken)
                .ConfigureAwait(false);
        }

        // Top-level only. A group that contains a race is already a parent of a session path.
        var top = relativeUnderOffice.Replace('\\', '/').Trim('/');
        if (top.Contains('/'))
            return;
        if (index.SessionRelativePaths.Contains(top))
            return;
        if (index.SessionRelativePaths.Any(path =>
                path.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase)))
            return;

        index.EmptyRaceGroupNames.Add(top);
    }

    private static bool IsSkippedRemoteRaceFolder(string name) =>
        string.Equals(name, PathService.RunScoreFolderName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, SharedFolderLinkService.DbsFolderName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Pre-Race", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("._", StringComparison.Ordinal)
        || name.Equals(PathService.AutosaveFolderName, StringComparison.OrdinalIgnoreCase);

    public static string FormatOfficeListMessage(int found, int removed)
    {
        if (found == 0 && removed == 0)
            return "No office folders found on OneDrive. Check Graph folder path in Admin.";

        var parts = new List<string>();
        if (found > 0)
            parts.Add($"Found {found} office folder(s).");
        if (removed > 0)
            parts.Add($"{removed} removed (not on OneDrive).");
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Status line after indexing one office. Must not say “no events” when OneDrive listed races
    /// but local placeholders were already present (created=0, pruned=0).
    /// </summary>
    public static string FormatOfficeSessionsRefreshMessage(
        string officeName,
        int created,
        int pruned,
        int remoteCount)
    {
        var parts = new List<string>();
        if (created > 0)
            parts.Add($"{created} new");
        if (pruned > 0)
            parts.Add($"{pruned} removed (moved/gone on OneDrive)");

        if (parts.Count > 0)
            return $"{officeName}: {string.Join(", ", parts)}.";

        if (remoteCount <= 0)
            return $"{officeName}: no races on OneDrive.";

        return remoteCount == 1
            ? $"{officeName}: 1 race — list up to date."
            : $"{officeName}: {remoteCount} races — list up to date.";
    }

    private async Task<bool> FolderExistsAsync(string drivePath, CancellationToken cancellationToken)
    {
        var url = ItemPathUrl(drivePath);
        using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var item = await JsonSerializer.DeserializeAsync<GraphDriveItem>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
        return item?.Folder is not null;
    }

    private async Task<List<string>> ListChildFoldersAsync(string parentPath, CancellationToken cancellationToken)
    {
        var items = await ListChildItemsAsync(parentPath, cancellationToken).ConfigureAwait(false) ?? [];
        return items.Where(i => i.IsFolder && !string.IsNullOrWhiteSpace(i.Name)).Select(i => i.Name!).ToList();
    }

    private async Task<List<DriveChild>?> ListChildItemsAsync(
        string parentPath,
        CancellationToken cancellationToken,
        bool notFoundReturnsNull = false)
    {
        var results = new List<DriveChild>();
        // Cellular: skip unused Graph item facets on every children page.
        var url = ItemPathUrl(parentPath, "children?$select=id,name,size,folder,file,lastModifiedDateTime");
        while (!string.IsNullOrEmpty(url))
        {
            using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return notFoundReturnsNull ? null : results;
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var page = await JsonSerializer.DeserializeAsync<GraphChildrenPage>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (page?.Value is not null)
            {
                foreach (var item in page.Value)
                {
                    results.Add(new DriveChild
                    {
                        Id = item.Id,
                        Name = item.Name,
                        IsFolder = item.Folder is not null,
                        IsFile = item.File is not null,
                        Size = item.Size,
                        LastModifiedUtc = item.LastModifiedDateTime?.UtcDateTime
                    });
                }
            }

            url = page?.OdataNextLink;
        }

        return results;
    }

    private async Task CollectDownloadJobsAsync(
        string cloudPath,
        string localPath,
        string sessionLocalRoot,
        List<DownloadJob> jobs,
        CancellationToken cancellationToken,
        SessionDownloadOptions? options = null)
    {
        List<DriveChild> children;
        try
        {
            children = await ListChildItemsAsync(cloudPath, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch
        {
            return;
        }

        Directory.CreateDirectory(localPath);
        var slim = options?.Role == CheckoutRole.Announcer;
        var overlayOnly = options?.AutosaveOverlayOnly == true;
        var underAppMeta = string.Equals(
            Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            PathService.AppMetaFolderName,
            StringComparison.OrdinalIgnoreCase);
        var underRunScore = string.Equals(
            Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            PathService.RunScoreFolderName,
            StringComparison.OrdinalIgnoreCase);
        var underAutosave = string.Equals(
            Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            PathService.AutosaveFolderName,
            StringComparison.OrdinalIgnoreCase);

        foreach (var item in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(item.Name))
                continue;

            var childCloud = JoinDrivePath(cloudPath, item.Name);
            var childLocal = Path.Combine(localPath, item.Name);
            var relative = Path.GetRelativePath(sessionLocalRoot, childLocal);

            if (item.IsFolder)
            {
                if (overlayOnly)
                {
                    // Session → RUNSCORE → _autosave only (skip tombstones / everything else).
                    if (!underRunScore && !underAutosave
                        && !string.Equals(item.Name, PathService.RunScoreFolderName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (underRunScore
                        && !string.Equals(item.Name, PathService.AutosaveFolderName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (item.Name.EndsWith(PathService.AutosaveTombstoneSuffix, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else if (slim)
                {
                    if (!AnnouncerDownloadPolicy.ShouldRecurse(relative))
                        continue;
                }
                else
                {
                    if (GraphSyncPolicy.ShouldSkipFolder(item.Name))
                        continue;
                    // Any date. RunScore appends if today's log or events file is already on disk,
                    // and a later Finish upload must not replace the OneDrive copy.
                    if (underRunScore && GraphSyncPolicy.ShouldSkipRunScoreDownloadFolder(item.Name))
                        continue;
                    // ._checkin: Manual Backup segments only (lock JSON is separate GETs; Finish trees stay local).
                    if (underAppMeta
                        && !string.Equals(item.Name, ManualBackupStore.FolderName, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                await CollectDownloadJobsAsync(
                        childCloud, childLocal, sessionLocalRoot, jobs, cancellationToken, options)
                    .ConfigureAwait(false);
            }
            else if (item.IsFile)
            {
                if (overlayOnly)
                {
                    // Files only under RUNSCORE\_autosave (not RUNSCORE root, not session root).
                    if (!underAutosave)
                        continue;
                }
                else if (slim && !AnnouncerDownloadPolicy.ShouldIncludeFile(relative, options?.AnnouncerEventFile))
                    continue;
                if (underRunScore && GraphSyncPolicy.IsIgnoredChipReadFile(item.Name))
                    continue;
                if (GraphSyncPolicy.IsEntriesDesignBackup(item.Name))
                    continue;
                jobs.Add(new DownloadJob(childCloud, childLocal, item.Name, item.Size, item.LastModifiedUtc));
            }
        }
    }

    private async Task DownloadFileWithGuardsAsync(
        DownloadJob job,
        AdaptiveTransferGate gate,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= GraphSyncPolicy.DownloadMaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DownloadFileOnceAsync(job.CloudPath, job.LocalPath, job.Size, cancellationToken)
                    .ConfigureAwait(false);
                gate.NoteSuccess();
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsTransientGraphFailure(ex, out var retryAfter))
            {
                last = ex;
                // Only shrink concurrency on real Graph throttle — network flakes just back off.
                if (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests
                    or System.Net.HttpStatusCode.ServiceUnavailable)
                    gate.NoteThrottle(retryAfter);
                if (attempt >= GraphSyncPolicy.DownloadMaxAttempts)
                    break;
                await Task.Delay(retryAfter ?? BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                last = ex;
                if (attempt >= GraphSyncPolicy.DownloadMaxAttempts)
                    break;
                await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                last = ex;
                break;
            }
        }

        throw last ?? new IOException("Download failed.");
    }

    /// <summary>GET one file. 404 returns false. Transient errors get one retry, then false.</summary>
    private async Task<bool> TryDownloadOptionalFileAsync(
        string cloudPath,
        string localPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DownloadFileOnceAsync(cloudPath, localPath, expectedSize: null, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }
            catch (HttpRequestException ex) when (IsTransientGraphFailure(ex, out var retryAfter) && attempt < 2)
            {
                await Task.Delay(retryAfter ?? BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private async Task DownloadFileOnceAsync(
        string cloudPath,
        string localPath,
        long? expectedSize,
        CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(localPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var partial = localPath + ".partial";
        try
        {
            if (File.Exists(partial))
                File.Delete(partial);

            var url = ItemPathUrl(cloudPath, "content");
            using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if ((int)resp.StatusCode is 429 or 503)
            {
                var retryAfter = ParseRetryAfter(resp);
                throw new HttpRequestException(
                    $"Graph throttled ({(int)resp.StatusCode}).",
                    null,
                    resp.StatusCode)
                {
                    Data = { ["RetryAfter"] = retryAfter }
                };
            }

            resp.EnsureSuccessStatusCode();
            await using (var src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var dst = new FileStream(
                             partial,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
                await dst.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var written = new FileInfo(partial).Length;
            if (expectedSize is long want && want > 0 && written != want)
            {
                File.Delete(partial);
                throw new IOException($"Size mismatch for {Path.GetFileName(localPath)}: got {written}, expected {want}.");
            }

            if (File.Exists(localPath))
                File.Delete(localPath);
            File.Move(partial, localPath);
        }
        finally
        {
            try
            {
                if (File.Exists(partial))
                    File.Delete(partial);
            }
            catch
            {
                // best-effort
            }
        }
    }

    private static bool IsTransientGraphFailure(HttpRequestException ex, out TimeSpan? retryAfter)
    {
        retryAfter = null;
        if (ex.Data["RetryAfter"] is TimeSpan ts)
            retryAfter = ts;
        if (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable)
            return true;
        // No status (connection reset / DNS flake) — retry.
        return ex.StatusCode is null;
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage resp)
    {
        if (resp.Headers.RetryAfter?.Delta is { } delta)
            return ClampRetryAfter(delta);
        if (resp.Headers.RetryAfter?.Date is { } date)
            return ClampRetryAfter(date - DateTimeOffset.UtcNow);
        return null;
    }

    private static TimeSpan ClampRetryAfter(TimeSpan value)
    {
        if (value < TimeSpan.FromMilliseconds(200))
            return TimeSpan.FromMilliseconds(200);
        if (value > TimeSpan.FromSeconds(15))
            return TimeSpan.FromSeconds(15);
        return value;
    }

    private static TimeSpan BackoffDelay(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(4000, 250 * Math.Pow(2, attempt - 1)));

    private async Task<int> UploadTreeAsync(
        string localPath,
        string cloudPath,
        long maxFileBytes,
        IProgress<string>? status,
        CancellationToken cancellationToken,
        AdaptiveTransferGate gate,
        string? progressLabel = null)
    {
        if (!Directory.Exists(localPath))
            return 0;

        var jobs = new List<UploadJob>();
        CollectUploadJobs(localPath, cloudPath, maxFileBytes, progressLabel ?? "files", jobs);
        var result = await UploadJobsParallelAsync(jobs, gate, status, cancellationToken)
            .ConfigureAwait(false);
        return result.Succeeded;
    }

    private static void CollectUploadJobs(
        string localPath,
        string cloudPath,
        long maxFileBytes,
        string progressLabel,
        List<UploadJob> jobs)
    {
        if (!Directory.Exists(localPath))
            return;

        // ._checkin: upload Manual Backup only (Finish backup trees stay local; lock JSON via dedicated PUTs).
        var underAppMeta = string.Equals(
            Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            PathService.AppMetaFolderName,
            StringComparison.OrdinalIgnoreCase);

        foreach (var dir in Directory.EnumerateDirectories(localPath))
        {
            var name = Path.GetFileName(dir);
            if (underAppMeta
                && !string.Equals(name, ManualBackupStore.FolderName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (GraphSyncPolicy.ShouldSkipFolder(name))
                continue;
            if (name.EndsWith(PathService.AutosaveTombstoneSuffix, StringComparison.OrdinalIgnoreCase))
                continue;

            CollectUploadJobs(dir, JoinDrivePath(cloudPath, name), maxFileBytes, progressLabel, jobs);
        }


        foreach (var file in Directory.EnumerateFiles(localPath))
        {
            if (GraphSyncPolicy.IsStaleIgnoredChipRead(file, DateTime.Today))
                continue;
            if (GraphSyncPolicy.IsEntriesDesignBackup(file))
                continue;
            if (GraphSyncPolicy.ShouldSkipFile(file, maxFileBytes))
                continue;
            jobs.Add(new UploadJob(file, JoinDrivePath(cloudPath, Path.GetFileName(file)!), progressLabel));
        }
    }

    private async Task<UploadBatchResult> UploadJobsParallelAsync(
        IReadOnlyList<UploadJob> jobs,
        AdaptiveTransferGate gate,
        IProgress<string>? status,
        CancellationToken cancellationToken)
    {
        if (jobs.Count == 0)
            return new UploadBatchResult(0, 0, 0, Array.Empty<string>());

        var total = jobs.Count;
        var succeeded = 0;
        var failed = 0;
        var eventFailed = 0;
        var completed = 0;
        var failedRels = new System.Collections.Concurrent.ConcurrentBag<string>();

        // Coarse N/M — matches download "Downloading n/total" so Finish is not a silent wait.
        status?.Report($"finish:upload-progress:0/{total}");

        var tasks = jobs.Select(async job =>
        {
            await using (await gate.AcquireAsync(cancellationToken).ConfigureAwait(false))
            {
                var isEvent = job.ProgressLabel.Contains("timing", StringComparison.OrdinalIgnoreCase)
                              || job.LocalPath.EndsWith(".event", StringComparison.OrdinalIgnoreCase);
                try
                {
                    await UploadFileWithGuardsAsync(job, gate, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref succeeded);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    Interlocked.Increment(ref failed);
                    if (isEvent)
                        Interlocked.Increment(ref eventFailed);
                    if (!string.IsNullOrWhiteSpace(job.SessionRelativePath))
                        failedRels.Add(job.SessionRelativePath);
                }

                var n = Interlocked.Increment(ref completed);
                status?.Report($"finish:upload-progress:{n}/{total}");
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return new UploadBatchResult(succeeded, failed, eventFailed, failedRels.ToList());
    }

    private async Task UploadFileWithGuardsAsync(
        UploadJob job,
        AdaptiveTransferGate gate,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= GraphSyncPolicy.UploadMaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await UploadFileAsync(job.LocalPath, job.CloudPath, cancellationToken).ConfigureAwait(false);
                gate.NoteSuccess();
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsTransientGraphFailure(ex, out var retryAfter))
            {
                last = ex;
                if (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests
                    or System.Net.HttpStatusCode.ServiceUnavailable)
                    gate.NoteThrottle(retryAfter);
                if (attempt >= GraphSyncPolicy.UploadMaxAttempts)
                    break;
                await Task.Delay(retryAfter ?? BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                last = ex;
                if (attempt >= GraphSyncPolicy.UploadMaxAttempts)
                    break;
                await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                last = ex;
                break;
            }
        }

        throw last ?? new IOException("Upload failed.");
    }

    /// <summary>
    /// OneDrive folder-as-ZIP. Returns file count on success, null if ZIP is unsupported / failed
    /// (caller should fall back to per-file download).
    /// </summary>
    private async Task<int?> TryDownloadFolderAsZipAsync(
        string cloudPath,
        string localFolder,
        IProgress<string>? status,
        CancellationToken cancellationToken)
    {
        var zipPath = Path.Combine(Path.GetTempPath(), "s2f-pack-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            var url = ItemPathUrl(cloudPath, "content");
            url += url.Contains('?', StringComparison.Ordinal) ? "&format=zip" : "?format=zip";

            status?.Report("Downloading race pack ZIP…");
            using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (resp.StatusCode is System.Net.HttpStatusCode.BadRequest
                or System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.MethodNotAllowed)
                return null;
            resp.EnsureSuccessStatusCode();

            await using (var src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var dst = File.Create(zipPath))
                await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);

            status?.Report("Unpacking race pack…");
            Directory.CreateDirectory(localFolder);
            System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, localFolder, overwriteFiles: true);

            // OneDrive sometimes nests entries under the folder name — flatten one level if needed.
            FlattenSingleRootZipIfNeeded(localFolder);

            return Directory.Exists(localFolder)
                ? Directory.EnumerateFiles(localFolder, "*", SearchOption.AllDirectories).Count()
                : 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(zipPath))
                    File.Delete(zipPath);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static void FlattenSingleRootZipIfNeeded(string localFolder)
    {
        try
        {
            var kids = Directory.GetFileSystemEntries(localFolder);
            if (kids.Length != 1 || !Directory.Exists(kids[0]))
                return;
            var nested = kids[0];
            var nestedName = Path.GetFileName(nested);
            var parentName = Path.GetFileName(localFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.Equals(nestedName, parentName, StringComparison.OrdinalIgnoreCase))
                return;

            foreach (var entry in Directory.GetFileSystemEntries(nested))
            {
                var dest = Path.Combine(localFolder, Path.GetFileName(entry));
                if (Directory.Exists(entry))
                {
                    if (Directory.Exists(dest))
                        continue;
                    Directory.Move(entry, dest);
                }
                else
                {
                    if (File.Exists(dest))
                        File.Delete(dest);
                    File.Move(entry, dest);
                }
            }

            try { Directory.Delete(nested, recursive: true); } catch { /* ignore */ }
        }
        catch
        {
            // leave as extracted
        }
    }

    private static void StripSkippedFoldersAfterUnpack(string librarySessionPath)
    {
        foreach (var name in GraphSyncPolicy.SkipFolderNames)
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(
                             librarySessionPath, name, SearchOption.AllDirectories))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
                }
            }
            catch
            {
                // ignore
            }
        }
    }

    /// <summary>
    /// OneDrive already has this log or events file from another laptop. Upload beside it.
    /// A missing item keeps the RunScore file name. A failed lookup also uses a new
    /// name so Finish cannot replace the existing cloud file.
    /// </summary>
    private async Task<string> ResolveLogUploadPathAsync(string cloudPath, CancellationToken cancellationToken)
    {
        if (!IsRunScoreLogCloudPath(cloudPath) && !IsIgnoredChipReadCloudPath(cloudPath))
            return cloudPath;

        var exists = await RemoteFileExistsAsync(cloudPath, cancellationToken).ConfigureAwait(false);
        if (exists == false)
            return cloudPath;

        var slash = cloudPath.LastIndexOf('/');
        var name = slash >= 0 ? cloudPath[(slash + 1)..] : cloudPath;
        var parent = slash >= 0 ? cloudPath[..slash] : "";
        var renamed = GraphSyncPolicy.DisambiguatedLogFileName(name, Environment.MachineName, DateTime.Now);
        return string.IsNullOrEmpty(parent) ? renamed : parent + "/" + renamed;
    }

    private static bool IsRunScoreLogCloudPath(string cloudPath)
    {
        var norm = cloudPath.Replace('\\', '/');
        foreach (var folder in new[] { "Logs", "Events" })
        {
            var marker = "/" + PathService.RunScoreFolderName + "/" + folder + "/";
            if (norm.Contains(marker, StringComparison.OrdinalIgnoreCase)
                || norm.StartsWith(PathService.RunScoreFolderName + "/" + folder + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsIgnoredChipReadCloudPath(string cloudPath)
    {
        var norm = cloudPath.Replace('\\', '/');
        var slash = norm.LastIndexOf('/');
        var file = slash >= 0 ? norm[(slash + 1)..] : norm;
        if (!GraphSyncPolicy.IsIgnoredChipReadFile(file))
            return false;
        var parent = slash >= 0 ? norm[..slash] : "";
        return parent.EndsWith("/" + PathService.RunScoreFolderName, StringComparison.OrdinalIgnoreCase)
            || parent.Equals(PathService.RunScoreFolderName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the drive item exists, false on 404, null when the lookup failed.</summary>
    private async Task<bool?> RemoteFileExistsAsync(string drivePath, CancellationToken cancellationToken)
    {
        var url = ItemPathUrl(drivePath);
        if (!url.EndsWith(':'))
            url += ":";
        url += "?$select=id";
        using var req = await CreateRequestAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;
        if ((int)resp.StatusCode is 429 or 503)
        {
            var retryAfter = ParseRetryAfter(resp);
            throw new HttpRequestException(
                $"Graph throttled ({(int)resp.StatusCode}).",
                null,
                resp.StatusCode)
            {
                Data = { ["RetryAfter"] = retryAfter }
            };
        }

        if (!resp.IsSuccessStatusCode)
            return null;
        return true;
    }

    private async Task UploadFileAsync(string localPath, string cloudPath, CancellationToken cancellationToken)
    {
        cloudPath = await ResolveLogUploadPathAsync(cloudPath, cancellationToken).ConfigureAwait(false);
        var info = new FileInfo(localPath);
        if (info.Length > 3_800_000)
        {
            await UploadLargeFileAsync(localPath, cloudPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        var url = ItemPathUrl(cloudPath, "content");
        // ReadWrite share: Manual Backup AppendTap must not fail while this PUT is in flight.
        await using var stream = OpenLocalReadShared(localPath);
        using var req = await CreateRequestAsync(HttpMethod.Put, url, cancellationToken).ConfigureAwait(false);
        req.Content = new StreamContent(stream);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if ((int)resp.StatusCode is 429 or 503)
        {
            var retryAfter = ParseRetryAfter(resp);
            throw new HttpRequestException(
                $"Graph throttled upload ({(int)resp.StatusCode}).",
                null,
                resp.StatusCode)
            {
                Data = { ["RetryAfter"] = retryAfter }
            };
        }

        resp.EnsureSuccessStatusCode();
    }

    private static FileStream OpenLocalReadShared(string localPath) =>
        new(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private async Task UploadLargeFileAsync(string localPath, string cloudPath, CancellationToken cancellationToken)
    {
        var sessionUrl = ItemPathUrl(cloudPath, "createUploadSession");
        using var sessionReq = await CreateRequestAsync(HttpMethod.Post, sessionUrl, cancellationToken)
            .ConfigureAwait(false);
        sessionReq.Content = new StringContent(
            """{"item":{"@microsoft.graph.conflictBehavior":"replace"}}""",
            Encoding.UTF8,
            "application/json");
        using var sessionResp = await _http.SendAsync(sessionReq, cancellationToken).ConfigureAwait(false);
        sessionResp.EnsureSuccessStatusCode();
        await using var sessionStream = await sessionResp.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        var session = await JsonSerializer.DeserializeAsync<UploadSessionResponse>(sessionStream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(session?.UploadUrl))
            throw new InvalidOperationException("Could not start large file upload session.");

        var fileInfo = new FileInfo(localPath);
        const int fragmentSize = 320 * 1024 * 10;
        await using var fileStream = OpenLocalReadShared(localPath);
        long offset = 0;
        while (offset < fileInfo.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = fileInfo.Length - offset;
            var chunk = (int)Math.Min(fragmentSize, remaining);
            var buffer = new byte[chunk];
            var read = await fileStream.ReadAsync(buffer.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                break;

            using var content = new ByteArrayContent(buffer, 0, read);
            content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + read - 1, fileInfo.Length);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var put = new HttpRequestMessage(HttpMethod.Put, session.UploadUrl) { Content = content };
            using var response = await _http.SendAsync(put, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            offset += read;
        }
    }

    /// <summary>
    /// Delete the folder in one Graph call. Falls back to per-child deletes if the folder
    /// DELETE is rejected (item missing / not a folder).
    /// </summary>
    private async Task DeleteRemoteFolderAsync(string cloudPath, CancellationToken cancellationToken)
    {
        try
        {
            // Trailing ':' required for path-addressed item ops (no :/content facet).
            var url = ItemPathUrl(cloudPath);
            if (!url.EndsWith(':'))
                url += ":";
            using var req = await CreateRequestAsync(HttpMethod.Delete, url, cancellationToken)
                .ConfigureAwait(false);
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode
                || resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to children.
        }

        await DeleteRemoteChildrenAsync(cloudPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteRemoteChildrenAsync(string cloudPath, CancellationToken cancellationToken)
    {
        List<DriveChild> children;
        try
        {
            children = await ListChildItemsAsync(cloudPath, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch
        {
            return;
        }

        // Parallel deletes — still a fallback path; primary is DeleteRemoteFolderAsync.
        using var gate = new SemaphoreSlim(Math.Min(8, Math.Max(1, children.Count)));
        var tasks = children.Select(async child =>
        {
            if (string.IsNullOrWhiteSpace(child.Id))
                return;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var url = $"{GraphRoot}/me/drive/items/{Uri.EscapeDataString(child.Id)}";
                using var req = await CreateRequestAsync(HttpMethod.Delete, url, cancellationToken)
                    .ConfigureAwait(false);
                using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Best effort
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static string? ToDriveRelative(string localPath, string libraryRoot, string graphDriveRoot)
    {
        if (string.IsNullOrWhiteSpace(localPath) || string.IsNullOrWhiteSpace(libraryRoot))
            return null;

        var fullLocal = Path.GetFullPath(localPath);
        var fullRoot = Path.GetFullPath(libraryRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!fullLocal.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return null;

        var underLibrary = fullLocal.Length == fullRoot.Length
            ? ""
            : fullLocal[(fullRoot.Length + 1)..].Replace('\\', '/');

        var driveRoot = NormalizeDrivePath(graphDriveRoot);
        return string.IsNullOrEmpty(driveRoot)
            ? underLibrary
            : string.IsNullOrEmpty(underLibrary)
                ? driveRoot
                : driveRoot + "/" + underLibrary;
    }

    public static string NormalizeDrivePath(string? graphDriveRoot)
    {
        if (string.IsNullOrWhiteSpace(graphDriveRoot))
            return "";
        return graphDriveRoot.Replace('\\', '/').Trim().Trim('/');
    }

    public static string JoinDrivePath(string left, string right)
    {
        var l = NormalizeDrivePath(left);
        var r = right.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(l))
            return r;
        if (string.IsNullOrEmpty(r))
            return l;
        return l + "/" + r;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private sealed record DownloadJob(
        string CloudPath,
        string LocalPath,
        string Name,
        long? Size,
        DateTime? LastModifiedUtc = null);

    private sealed record UploadJob(
        string LocalPath,
        string CloudPath,
        string ProgressLabel,
        string? SessionRelativePath = null);

    private readonly record struct UploadBatchResult(
        int Succeeded,
        int Failed,
        int EventFailed,
        IReadOnlyList<string> FailedRelativePaths);

    /// <summary>
    /// Starts at full parallelism; on Graph 429/503 holds permits down to the floor and
    /// applies a shared cooldown so other workers wait. Successes release held permits back toward max.
    /// Shared by session download and Finish / mid-race upload.
    /// </summary>
    private sealed class AdaptiveTransferGate : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate;
        private readonly int _max;
        private readonly int _floor;
        private readonly object _sync = new();
        private int _held;
        private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;

        public AdaptiveTransferGate(int max, int floor)
        {
            _max = Math.Max(1, max);
            _floor = Math.Clamp(floor, 1, _max);
            _gate = new SemaphoreSlim(_max, _max);
        }

        public async Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan wait;
                lock (_sync)
                    wait = _cooldownUntil - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);

                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                lock (_sync)
                {
                    if (DateTimeOffset.UtcNow < _cooldownUntil)
                    {
                        _gate.Release();
                        continue;
                    }
                }

                return new GateLease(_gate);
            }
        }

        public void NoteThrottle(TimeSpan? retryAfter)
        {
            var delay = ClampRetryAfter(retryAfter ?? TimeSpan.FromSeconds(2));
            lock (_sync)
            {
                var until = DateTimeOffset.UtcNow + delay;
                if (until > _cooldownUntil)
                    _cooldownUntil = until;

                // Hold permits so effective concurrency drops toward floor (keep 8 when healthy).
                var targetHeld = _max - _floor;
                while (_held < targetHeld && _gate.Wait(0))
                    _held++;
            }
        }

        public void NoteSuccess()
        {
            lock (_sync)
            {
                if (_held <= 0)
                    return;
                if (DateTimeOffset.UtcNow < _cooldownUntil)
                    return;
                _held--;
                _gate.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            _gate.Dispose();
            return ValueTask.CompletedTask;
        }

        private sealed class GateLease : IAsyncDisposable
        {
            private SemaphoreSlim? _gate;

            public GateLease(SemaphoreSlim gate) => _gate = gate;

            public ValueTask DisposeAsync()
            {
                var g = Interlocked.Exchange(ref _gate, null);
                g?.Release();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class DriveChild
    {
        public string? Id { get; init; }
        public string? Name { get; init; }
        public bool IsFolder { get; init; }
        public bool IsFile { get; init; }
        public long? Size { get; init; }
        public DateTime? LastModifiedUtc { get; init; }
    }

    private sealed class GraphChildrenPage
    {
        public List<GraphDriveItem>? Value { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("@odata.nextLink")]
        public string? OdataNextLink { get; set; }
    }

    private sealed class GraphDriveItem
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public long? Size { get; set; }
        public object? Folder { get; set; }
        public object? File { get; set; }
        public DateTimeOffset? LastModifiedDateTime { get; set; }
    }

    private sealed class UploadSessionResponse
    {
        public string? UploadUrl { get; set; }
    }
}
