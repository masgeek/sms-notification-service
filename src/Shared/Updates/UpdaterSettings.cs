using System.Text.Json;
using System.Text.Json.Serialization;

namespace FeeSyncer.Shared;

public enum ApplyMode
{
    /// <summary>Restart the FeeSyncer services as soon as the update is staged (default).</summary>
    Immediate,

    /// <summary>Restart in the next maintenance window.</summary>
    InWindow,

    /// <summary>Swap at the next natural restart; force a controlled restart after <see cref="UpdaterSettings.MaxPendingDays"/>.</summary>
    AtRestart,
}

/// <summary>Admin policy, read from <c>updatersettings.json</c> in the machine config directory.</summary>
public sealed class UpdaterSettings
{
    public bool Enabled { get; set; } = true;
    public string Channel { get; set; } = SignedUpdateManifest.StableChannel;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ApplyMode ApplyMode { get; set; } = ApplyMode.Immediate;

    public string MaintenanceWindow { get; set; } = "01:00-05:00";
    public int MaxPendingDays { get; set; } = 7;
    public int ImmediateMaxWaitMinutes { get; set; } = 30;
    public int CheckIntervalMinutes { get; set; } = 360;
    public int HealthCheckMinutes { get; set; } = 5;
    public string? PinnedVersion { get; set; }
    public string? MaxVersion { get; set; }

    public MaintenanceWindow Window =>
        Shared.MaintenanceWindow.TryParse(MaintenanceWindow, out var window) ? window : Shared.MaintenanceWindow.Default;

    public static UpdaterSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new UpdaterSettings();

            return JsonSerializer.Deserialize<UpdaterSettings>(File.ReadAllText(path), JsonOptions) ?? new UpdaterSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLogger.Warn("Updater", $"Ignoring unreadable {path}: {ex.Message}");
            return new UpdaterSettings();
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
