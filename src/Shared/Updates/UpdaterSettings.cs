using System.Text.Json;
using System.Text.Json.Nodes;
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
    /// <summary>Folder (local, USB or UNC share) holding latest.json, latest.json.sig and payload zips; used before the internet.</summary>
    public string? LocalSourcePath { get; set; }

    /// <summary>Folder this machine copies each verified manifest and payload into, so other machines can use it as their LocalSourcePath.</summary>
    public string? MirrorPublishPath { get; set; }

    /// <summary>Optional https endpoint that receives a JSON POST when an update rolls back, is quarantined or checks keep failing.</summary>
    public string? AlertWebhookUrl { get; set; }

    public string? PinnedVersion { get; set; }
    public string? MaxVersion { get; set; }

    public MaintenanceWindow Window =>
        Shared.MaintenanceWindow.TryParse(MaintenanceWindow, out var window) ? window : Shared.MaintenanceWindow.Default;

    public const int MinCheckIntervalMinutes = 5;
    public const int MaxCheckIntervalMinutes = 7 * 24 * 60;

    public static string DefaultPath() => Path.Combine(ConfigPathResolver.GetProgramDataDir(), "updatersettings.json");

    /// <summary>
    /// Changes only <c>checkIntervalMinutes</c> in an existing settings file and keeps every other value.
    /// Throws if the file is missing or cannot be parsed, so a policy file is never overwritten blindly.
    /// </summary>
    public static void SaveCheckInterval(string path, int minutes)
    {
        var root = JsonNode.Parse(
            File.ReadAllText(path),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
            ?? throw new JsonException($"{path} does not hold a JSON object.");

        var key = root.Select(property => property.Key).FirstOrDefault(name => string.Equals(name, "checkIntervalMinutes", StringComparison.OrdinalIgnoreCase))
            ?? "checkIntervalMinutes";
        root[key] = Math.Clamp(minutes, MinCheckIntervalMinutes, MaxCheckIntervalMinutes);

        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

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
