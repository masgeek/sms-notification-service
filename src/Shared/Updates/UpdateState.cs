using System.Text.Json;

namespace FeeSyncer.Shared;

public sealed record PendingUpdate(string Version, string From, DateTimeOffset StagedAt, bool Urgent, string? Notes = null);

public sealed record ApplyRecord(string From, string To, int Attempts, DateTimeOffset StartedAt, string[]? Active = null);

/// <summary>Small JSON state files in the Updater's ProgramData directory, written atomically.</summary>
public sealed class UpdateStateStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly UpdaterPaths _paths;

    public UpdateStateStore(UpdaterPaths paths) => _paths = paths;

    public PendingUpdate? LoadPending() => Load<PendingUpdate>(_paths.PendingFile);
    public void SavePending(PendingUpdate pending) => Save(_paths.PendingFile, pending);
    public void ClearPending() => Delete(_paths.PendingFile);

    public ApplyRecord? LoadApply() => Load<ApplyRecord>(_paths.ApplyFile);
    public void SaveApply(ApplyRecord apply) => Save(_paths.ApplyFile, apply);
    public void ClearApply() => Delete(_paths.ApplyFile);

    public IReadOnlySet<string> LoadQuarantine() =>
        (Load<List<string>>(_paths.QuarantineFile) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void Quarantine(string version)
    {
        var all = LoadQuarantine().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (all.Add(version))
            Save(_paths.QuarantineFile, all.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public long LoadSequence() =>
        long.TryParse(File.Exists(_paths.SequenceFile) ? File.ReadAllText(_paths.SequenceFile).Trim() : null, out var value) ? value : 0;

    public void SaveSequence(long sequence)
    {
        Directory.CreateDirectory(_paths.StateDir);
        File.WriteAllText(_paths.SequenceFile, sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public void MarkRestartIntent()
    {
        Directory.CreateDirectory(_paths.StateDir);
        File.WriteAllText(_paths.RestartIntentFile, DateTimeOffset.UtcNow.ToString("O"));
    }

    public bool HasRestartIntent => File.Exists(_paths.RestartIntentFile);
    public void ClearRestartIntent() => Delete(_paths.RestartIntentFile);

    public void WriteStatus(UpdaterStatus status) => Save(_paths.StatusFile, status);
    public UpdaterStatus? LoadStatus() => Load<UpdaterStatus>(_paths.StatusFile);

    private static T? Load<T>(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : default;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            AppLogger.Warn("Updater", $"Ignoring unreadable state file {path}: {ex.Message}");
            return default;
        }
    }

    private void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(_paths.StateDir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
        File.Move(temp, path, overwrite: true);
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* best effort */ }
    }
}

/// <summary>What the Tray shows; mirrors <c>status.json</c>.</summary>
public sealed record UpdaterStatus(
    string State,
    string? InstalledVersion,
    string? PendingVersion,
    string? LastResult,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SnoozedUntil = null,
    string? PendingNotes = null,
    string? LastAlert = null,
    string? UpdaterVersion = null,
    string? LastAlertKind = null,
    string? LastAlertVersion = null,
    DateTimeOffset? LastAlertAt = null);
