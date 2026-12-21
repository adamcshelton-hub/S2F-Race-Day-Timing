namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Copy and rules for overwriting an official gun from Capture or History.
/// </summary>
public static class GunTimeConfirm
{
    public const string ConfirmLabel = "Confirm";
    public const string KeepCurrentLabel = "Keep Current";
    public const string CaptureTitle = "Change Gun Time";
    public const string HistoryTitle = "Use This Gun Time";

    /// <summary>
    /// Capture fills an empty Gun Time immediately. Any stored gun or typed digits
    /// already in the boxes needs a confirm before overwrite.
    /// </summary>
    public static bool CaptureNeedsConfirm(
        bool hasStoredGun,
        string? hour,
        string? minute,
        string? second,
        string? fraction) =>
        hasStoredGun
        || !string.IsNullOrEmpty(hour)
        || !string.IsNullOrEmpty(minute)
        || !string.IsNullOrEmpty(second)
        || !string.IsNullOrEmpty(fraction);

    public static string CaptureMessage(string newGunHhMmSs) =>
        "Change the current gun time to " + newGunHhMmSs + "?";

    public static string HistoryMessage(string gunHhMmSs) =>
        "Use " + gunHhMmSs + " as the official gun time for this clock?";
}
