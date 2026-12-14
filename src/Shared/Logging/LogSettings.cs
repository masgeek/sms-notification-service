using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;

namespace FeeSyncer.Shared.Logging;

/// <summary>
/// Log rotation and retention settings shared by every FeeSyncer process.
/// </summary>
/// <remarks>
/// Precedence, lowest to highest: built-in defaults (or the caller's per-application defaults),
/// the machine-wide <c>logsettings.json</c> in the ProgramData folder, the process's own
/// configuration (<c>Log:*</c> keys, including environment variables such as <c>Log__RetentionDays</c>),
/// then the older per-service keys (<c>SmsService:LogRetentionDays</c>, <c>Agent:MaxLogFileSizeMb</c>).
/// </remarks>
public sealed record LogSettings
{
    public const string SectionName = "Log";
    public const string FileName = "logsettings.json";

    private static readonly RollingInterval[] AllowedIntervals =
    [
        RollingInterval.Hour,
        RollingInterval.Day,
        RollingInterval.Month,
        RollingInterval.Year,
        RollingInterval.Infinite,
    ];

    /// <summary>Days to keep rolled files (1-365).</summary>
    public int RetentionDays { get; init; } = 7;

    /// <summary>Size at which a file rolls over inside its interval, in MB (1-1024).</summary>
    public long MaxFileSizeMb { get; init; } = 10;

    /// <summary>Most rolled files kept per process (Sms, Agent, ...); the oldest are deleted first. 0 means no limit.</summary>
    public int MaxFileCount { get; init; } = 60;

    /// <summary>Cap for the whole log folder in MB; the oldest files are deleted first. 0 turns the cap off.</summary>
    public long MaxTotalSizeMb { get; init; } = 500;

    /// <summary>How often a new file starts: Hour, Day, Month, Year or Infinite.</summary>
    public RollingInterval RollingInterval { get; init; } = RollingInterval.Day;

    public LogSettings Normalize() => this with
    {
        RetentionDays = Math.Clamp(RetentionDays, 1, 365),
        MaxFileSizeMb = Math.Clamp(MaxFileSizeMb, 1, 1024),
        MaxFileCount = Math.Clamp(MaxFileCount, 0, 10_000),
        MaxTotalSizeMb = Math.Clamp(MaxTotalSizeMb, 0, 1024 * 1024),
        RollingInterval = AllowedIntervals.Contains(RollingInterval) ? RollingInterval : RollingInterval.Day,
    };

    /// <param name="serviceConfig">Looks up a configuration key such as <c>Log:RetentionDays</c> in the calling process; null when absent.</param>
    /// <param name="legacySection">Section holding the older <c>LogRetentionDays</c> and <c>MaxLogFileSizeMb</c> keys, if the service has one.</param>
    /// <param name="defaults">Per-application defaults used when nothing else sets a value.</param>
    /// <param name="globalFile">Path of the machine-wide file. Null uses the ProgramData file (skipped in Debug builds).</param>
    public static LogSettings Resolve(
        Func<string, string?> serviceConfig,
        string? legacySection = null,
        LogSettings? defaults = null,
        string? globalFile = null)
    {
        var settings = defaults ?? new LogSettings();

        var file = globalFile ?? (ConfigPathResolver.IsDevelopment() ? null : Path.Combine(ConfigPathResolver.GetProgramDataDir(), FileName));
        var fileValues = ReadFile(file);
        settings = Apply(settings, key => fileValues.GetValueOrDefault(key));
        settings = Apply(settings, serviceConfig);

        if (!string.IsNullOrWhiteSpace(legacySection))
        {
            settings = settings with
            {
                RetentionDays = ParseInt(serviceConfig($"{legacySection}:LogRetentionDays"), settings.RetentionDays),
                MaxFileSizeMb = ParseLong(serviceConfig($"{legacySection}:MaxLogFileSizeMb"), settings.MaxFileSizeMb),
            };
        }

        return settings.Normalize();
    }

    /// <summary>Path of the machine-wide settings file.</summary>
    public static string GlobalFilePath() => Path.Combine(ConfigPathResolver.GetProgramDataDir(), FileName);

    /// <summary>Defaults plus whatever the machine-wide file sets. Used by the Tray Settings screen.</summary>
    public static LogSettings LoadGlobal(string? path = null) =>
        Resolve(_ => null, globalFile: path ?? GlobalFilePath());

    /// <summary>Writes the machine-wide file, keeping any other content it holds.</summary>
    public static void SaveGlobal(LogSettings settings, string? path = null)
    {
        path ??= GlobalFilePath();
        var normalized = settings.Normalize();

        JsonObject root = new();
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing)
            {
                root = existing;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Replace an unreadable file rather than refuse to save.
        }

        root[SectionName] = new JsonObject
        {
            ["RetentionDays"] = normalized.RetentionDays,
            ["MaxFileSizeMb"] = normalized.MaxFileSizeMb,
            ["MaxFileCount"] = normalized.MaxFileCount,
            ["MaxTotalSizeMb"] = normalized.MaxTotalSizeMb,
            ["RollingInterval"] = normalized.RollingInterval.ToString(),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Looks up settings through environment variables (<c>Log__RetentionDays</c>) for processes without a configuration system.</summary>
    public static string? FromEnvironment(string key) =>
        Environment.GetEnvironmentVariable(key.Replace(":", "__", StringComparison.Ordinal));

    private static LogSettings Apply(LogSettings current, Func<string, string?> get) => current with
    {
        RetentionDays = ParseInt(get($"{SectionName}:RetentionDays"), current.RetentionDays),
        MaxFileSizeMb = ParseLong(get($"{SectionName}:MaxFileSizeMb"), current.MaxFileSizeMb),
        MaxFileCount = ParseInt(get($"{SectionName}:MaxFileCount"), current.MaxFileCount),
        MaxTotalSizeMb = ParseLong(get($"{SectionName}:MaxTotalSizeMb"), current.MaxTotalSizeMb),
        RollingInterval = ParseInterval(get($"{SectionName}:RollingInterval"), current.RollingInterval),
    };

    private static Dictionary<string, string> ReadFile(string? path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return values;
        }

        try
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(SectionName, out var section)
                && section.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in section.EnumerateObject())
                {
                    values[$"{SectionName}:{property.Name}"] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? string.Empty
                        : property.Value.ToString();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A broken or unreadable settings file must never stop a service from logging.
        }

        return values;
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static long ParseLong(string? value, long fallback) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static RollingInterval ParseInterval(string? value, RollingInterval fallback) =>
        Enum.TryParse<RollingInterval>(value, ignoreCase: true, out var parsed) && AllowedIntervals.Contains(parsed)
            ? parsed
            : fallback;
}
