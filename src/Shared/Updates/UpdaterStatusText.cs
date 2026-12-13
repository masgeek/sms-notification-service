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

    /// <summary>What the window says while a button's command is running.</summary>
    public static string Working(string verb) => verb switch
    {
        "CHECK" => "Checking for updates...",
        "UPDATE_NOW" => "Asking the updater to install now...",
        _ => "Working...",
    };

    /// <summary>The outcome of a finished check, from the status the updater reported afterwards.</summary>
    public static string CheckFinished(UpdaterStatus? status) =>
        string.IsNullOrWhiteSpace(status?.LastResult) ? "The check finished." : "Check finished: " + status.LastResult.Trim();

    /// <summary>Progress line after "Update now" has been accepted, or null once nothing is left to wait for.</summary>
    public static string? UpdateProgress(UpdaterStatus? status) => status?.State switch
    {
        "applying" => "Installing the update. The services restart briefly...",
        "waiting" when !string.IsNullOrEmpty(status.PendingVersion) =>
            $"Update {status.PendingVersion} is queued. It installs as soon as both services are idle.",
        _ => null,
    };

    /// <summary>The outcome of "Update now" once the updater stopped applying or waiting.</summary>
    public static string UpdateFinished(UpdaterStatus? status) =>
        string.IsNullOrWhiteSpace(status?.LastResult) ? "The update request finished." : status.LastResult.Trim();

    public static string SnoozeConfirmed(int minutes) => minutes switch
    {
        <= 0 => "Updates resumed.",
        60 => "Updates paused for 1 hour.",
        1440 => "Updates paused for 24 hours.",
        _ => $"Updates paused for {minutes} minutes.",
    };

    public static string Snooze(UpdaterStatus? status, DateTimeOffset now) =>
        status?.SnoozedUntil is { } until && until > now
            ? "Paused until " + until.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : "Not paused";
}
