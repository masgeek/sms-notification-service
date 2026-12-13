namespace FeeSyncer.Shared;

/// <summary>Plain-language lines for the Tray's Updater window; kept here so they can be unit tested.</summary>
public static class UpdaterStatusText
{
    public static string State(UpdaterStatus? status) => status?.State switch
    {
        null => "The update service is not running.",
        "starting" => "Starting",
        "idle" => "Up to date, checking regularly",
        "waiting" => "An update is ready and waiting for a safe moment",
        "applying" => "Applying an update",
        "disabled" => "Automatic updates are off",
        var other => other,
    };

    public static string Pending(UpdaterStatus? status) =>
        string.IsNullOrEmpty(status?.PendingVersion) ? "None" : status.PendingVersion;

    public static string Notes(UpdaterStatus? status) =>
        string.IsNullOrWhiteSpace(status?.PendingNotes) ? string.Empty : status.PendingNotes.Trim();

    public static string Alert(UpdaterStatus? status) =>
        string.IsNullOrWhiteSpace(status?.LastAlert) ? string.Empty : status.LastAlert;

    public static string Snooze(UpdaterStatus? status, DateTimeOffset now) =>
        status?.SnoozedUntil is { } until && until > now
            ? "Paused until " + until.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : "Not paused";
}
