using S2F.RaceDayCheckout.Core.Models;

namespace S2F.RaceDayCheckout.Core.Services;

public sealed class CloudSyncResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public int FilesTransferred { get; init; }

    /// <summary>DownloadLiveGunTimes replaced <c>._checkin/race-starts.json</c>.</summary>
    public bool RaceStartsUpdated { get; init; }

    /// <summary>DownloadLiveGunTimes replaced <c>RUNSCORE/guntimes.csv</c>.</summary>
    public bool GunTimesCsvUpdated { get; init; }

    /// <summary>
    /// Session-relative paths that failed during Finish upload (partial failure).
    /// Empty on full success or when the whole planned set should be retried (timeout / hard fail).
    /// </summary>
    public IReadOnlyList<string> FailedRelativePaths { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Non-blocking Finish note (oversized RunScore log left on the laptop).
    /// Success stays true — the next laptop does not need this file.
    /// </summary>
    public string? SkippedNote { get; init; }
}

/// <summary>
/// App-owned sync between local <c>LibraryRoot</c> and Business OneDrive via Microsoft Graph
/// (shared race account <c>/me/drive</c>).
/// Race-day laptops do not use the OneDrive desktop client — Graph is the only cloud path.
/// </summary>
public interface ICloudLibrarySync
{
    /// <summary>True when a Graph token is available (signed in).</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Probe known office folder names only. Create local folders that exist on OneDrive
    /// and remove local ones confirmed missing. Does not walk events.
    /// A timed-out probe must not remove anything.
    /// </summary>
    Task<CloudSyncResult> RefreshOfficeListAsync(
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        string? protectSessionPath = null);

    /// <summary>
    /// Index session leaves under one office (placeholders with RUNSCORE) so
    /// <see cref="LibraryScanner"/> can list events for that office only.
    /// </summary>
    Task<CloudSyncResult> RefreshOfficeSessionsAsync(
        string libraryRoot,
        string graphDriveRoot,
        string officeName,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        string? protectSessionPath = null);

    /// <summary>
    /// List <b>one</b> folder’s children under the library (cellular — no recursion).
    /// Creates matching empty local dirs and removes immediate local folders that are not
    /// in that completed list. When <paramref name="probeSessionLeaves"/> is true,
    /// also creates RUNSCORE placeholders for children that are session leaves on OneDrive.
    /// </summary>
    Task<CloudSyncResult> RefreshFolderChildrenAsync(
        string libraryRoot,
        string graphDriveRoot,
        string relativeUnderLibrary,
        bool probeSessionLeaves = false,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        string? protectSessionPath = null);

    /// <summary>
    /// Download a session pack into the local library path.
    /// Timing (default): RUNSCORE, .event, ._checkin files, DB's. Skips _autosave.
    /// Reclaim (<see cref="SessionDownloadOptions.ForReclaimAutosaveOverlay"/>): only RUNSCORE\_autosave.
    /// Announcer (<see cref="SessionDownloadOptions.ForAnnouncer"/>): assigned .event + DB's only.
    /// Announcer mid-race (<see cref="SessionDownloadOptions.ForAnnouncerDbsRefresh"/>): DB's only.
    /// Manual Backup mid-race (<see cref="SessionDownloadOptions.ForManualBackupOnly"/>): ._checkin/manual_backup only.
    /// </summary>
    Task<CloudSyncResult> DownloadSessionAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        SessionDownloadOptions? options = null);

    /// <summary>
    /// Download only <c>._checkin/s2f_session.json</c> for the given session leaves (parallel).
    /// 404 means that race has no assignment yet. Does not pull race files.
    /// </summary>
    Task<CloudSyncResult> DownloadSessionRolesAsync(
        IReadOnlyList<string> librarySessionPaths,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default);

    /// <summary>Name-only <c>*.event</c> children of one session folder. No file bytes.</summary>
    Task<IReadOnlyList<string>> ListRemoteEventFileNamesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>Upload <c>._checkin/s2f_session.json</c> only.</summary>
    Task<CloudSyncResult> UploadSessionRolesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>Upload <c>._checkin/race-starts.json</c> only (Admin save / Finish write-back).</summary>
    Task<CloudSyncResult> UploadRaceStartsAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Upload <c>._checkin/race-starts.json</c> and then <c>RUNSCORE/guntimes.csv</c>.
    /// Two small PUTs. Json goes first so a takeover that lands between them can rebuild the csv.
    /// Session download does not pull <c>._checkin</c> except Manual Backup, and mid-race backup
    /// does not upload RUNSCORE, so force takeover would otherwise miss live guns.
    /// Default is a no-op so test doubles keep compiling.
    /// </summary>
    Task<CloudSyncResult> UploadLiveGunTimesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string gunTimesCsvPath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult
        {
            Success = true,
            Message = "Gun times stay on this laptop."
        });

    /// <summary>
    /// GET those two files only. Does not list the session.
    /// 404 is success with zero files. When <paramref name="activeRunScorePath"/> is set and the
    /// csv arrives, it is also copied into Active RUNSCORE.
    /// </summary>
    Task<CloudSyncResult> DownloadLiveGunTimesAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string? activeRunScorePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult
        {
            Success = true,
            Message = "Gun times not refreshed."
        });

    /// <summary>
    /// Upload scoped race files from the local library session to OneDrive.
    /// When <paramref name="onlyRelativePaths"/> is set (Finish), only those session-relative
    /// files are uploaded (+ lock metadata). Empty list = locks only (no race changes).
    /// </summary>
    Task<CloudSyncResult> UploadSessionAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? onlyRelativePaths = null);

    /// <summary>Upload a local folder tree to the matching cloud path (e.g. _autosave or DB's).</summary>
    Task<CloudSyncResult> UploadFolderAsync(
        string localFolderPath,
        string libraryRoot,
        string graphDriveRoot,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Upload specific local files under LibraryRoot (mid-race: only paths just mirrored).
    /// Skips paths outside the library or over MidRaceMaxFileBytes.
    /// </summary>
    Task<CloudSyncResult> UploadLocalFilesAsync(
        IReadOnlyList<string> localFilePaths,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Upload only <c>._checkin/_checkout.json</c> (+ history) — heartbeat / checkout acquire.
    /// Never walks Finish backup trees under the meta folder.
    /// </summary>
    Task<CloudSyncResult> UploadCheckoutLockAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Download only <c>._checkin/_checkout.json</c> into the local Library session (overwrite).
    /// Used before heartbeat / mirror so a sleeping laptop cannot re-upload a stale lock after soft takeover.
    /// 404 leaves local lock unchanged and returns Success with 0 files.
    /// </summary>
    Task<CloudSyncResult> DownloadCheckoutLockAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-delete one Library file on Graph (Manual Backup Prior archive). Missing remote is OK.
    /// </summary>
    Task<CloudSyncResult> DeleteLibraryFileAsync(
        string localFilePath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rename one Library file on Graph in the same folder. Does not upload a second copy.
    /// 409 (new name already exists) and 404 are failures — the caller uploads, then deletes the old name.
    /// </summary>
    Task<CloudSyncResult> RenameLibraryFileAsync(
        string localFilePath,
        string newFileName,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Append one or many Manual Backup taps to this device’s <c>current.jsonl</c> in a single
    /// Graph RMW (GET → id-merge → PUT → verify). Same contract as Staffing <c>appendDeviceTaps</c>.
    /// Caps at <see cref="ManualBackupStore.MaxBatch"/>. Empty input is a no-op success.
    /// </summary>
    Task<CloudSyncResult> AppendManualBackupTapsAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string location,
        string deviceId,
        string displayName,
        IReadOnlyList<ManualBackupTap> taps,
        CancellationToken cancellationToken = default);

    /// <summary>Delete all files under a remote folder (used to clear cloud _autosave after Finish).</summary>
    Task<CloudSyncResult> ClearRemoteFolderAsync(
        string localFolderPath,
        string libraryRoot,
        string graphDriveRoot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Move a top-level live-office folder (flat race or whole Race Group) into
    /// <c>Past Races/{Office} Past Races/{Year}/{item}</c> on OneDrive, then reconcile local Library.
    /// </summary>
    Task<CloudSyncResult> MoveOfficeItemToPastRacesAsync(
        string libraryRoot,
        string graphDriveRoot,
        string officeName,
        string itemFolderName,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Download company RunScore vendor credentials from the fixed OneDrive path
    /// <c>._s2f/runscore-vendor-secrets.json</c> and write the local AppData cache.
    /// One path GET only — never lists root. Short budget; failure leaves prior cache intact.
    /// </summary>
    Task<CloudSyncResult> SyncRunScoreVendorSecretsAsync(
        string graphDriveRoot,
        CancellationToken cancellationToken = default);
}

public sealed class NullCloudLibrarySync : ICloudLibrarySync
{
    public bool IsAvailable => false;

    public Task<CloudSyncResult> RefreshOfficeListAsync(
        string libraryRoot, string graphDriveRoot, IProgress<string>? status = null, CancellationToken cancellationToken = default, string? protectSessionPath = null) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> RefreshOfficeSessionsAsync(
        string libraryRoot, string graphDriveRoot, string officeName, IProgress<string>? status = null, CancellationToken cancellationToken = default, string? protectSessionPath = null) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> RefreshFolderChildrenAsync(
        string libraryRoot, string graphDriveRoot, string relativeUnderLibrary, bool probeSessionLeaves = false, IProgress<string>? status = null, CancellationToken cancellationToken = default, string? protectSessionPath = null) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> DownloadSessionAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, IProgress<string>? status = null, CancellationToken cancellationToken = default, SessionDownloadOptions? options = null) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in — using local library." });

    public Task<CloudSyncResult> DownloadSessionRolesAsync(
        IReadOnlyList<string> librarySessionPaths, string libraryRoot, string graphDriveRoot, IProgress<string>? status = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<IReadOnlyList<string>> ListRemoteEventFileNamesAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public Task<CloudSyncResult> UploadSessionRolesAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in — saved on this laptop." });

    public Task<CloudSyncResult> UploadRaceStartsAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in — saved on this laptop." });

    public Task<CloudSyncResult> UploadSessionAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, IProgress<string>? status = null, CancellationToken cancellationToken = default, IReadOnlyList<string>? onlyRelativePaths = null) =>
        Task.FromResult(new CloudSyncResult { Success = false, Message = "Sign in to OneDrive to upload race files." });

    public Task<CloudSyncResult> UploadFolderAsync(
        string localFolderPath, string libraryRoot, string graphDriveRoot, IProgress<string>? status = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> UploadLocalFilesAsync(
        IReadOnlyList<string> localFilePaths, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> UploadCheckoutLockAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> DownloadCheckoutLockAsync(
        string librarySessionPath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> DeleteLibraryFileAsync(
        string localFilePath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> RenameLibraryFileAsync(
        string localFilePath, string newFileName, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = false, Message = "Graph not signed in." });

    public Task<CloudSyncResult> AppendManualBackupTapsAsync(
        string librarySessionPath,
        string libraryRoot,
        string graphDriveRoot,
        string location,
        string deviceId,
        string displayName,
        IReadOnlyList<ManualBackupTap> taps,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in — taps saved on this laptop." });

    public Task<CloudSyncResult> ClearRemoteFolderAsync(
        string localFolderPath, string libraryRoot, string graphDriveRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = true, Message = "Graph not signed in." });

    public Task<CloudSyncResult> MoveOfficeItemToPastRacesAsync(
        string libraryRoot,
        string graphDriveRoot,
        string officeName,
        string itemFolderName,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." });

    public Task<CloudSyncResult> SyncRunScoreVendorSecretsAsync(
        string graphDriveRoot,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CloudSyncResult { Success = false, Message = "Sign in to OneDrive first." });
}
