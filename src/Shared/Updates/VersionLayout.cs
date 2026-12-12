using System.Diagnostics;
using System.IO.Compression;

namespace FeeSyncer.Shared;

/// <summary>Directory junction operations, abstracted so layout logic can be tested and spiked (S5).</summary>
public interface IJunction
{
    string? GetTarget(string link);
    void Create(string link, string target);
    void Remove(string link);
}

public sealed class WindowsJunction : IJunction
{
    public string? GetTarget(string link)
    {
        var info = new DirectoryInfo(link);
        if (!info.Exists)
            return null;

        return info.LinkTarget is { } target ? Path.GetFullPath(target, Path.GetDirectoryName(link)!) : null;
    }

    public void Create(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new IOException("Could not start cmd.exe");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new IOException($"mklink /J failed ({process.ExitCode}): {process.StandardError.ReadToEnd().Trim()}");
    }

    // Deleting a junction without recursion removes the link and never touches the target.
    public void Remove(string link) => Directory.Delete(link, recursive: false);
}

/// <summary>Where the Updater keeps versions and state.</summary>
public sealed record UpdaterPaths(string AppRoot, string StateDir)
{
    public string VersionsDir => Path.Combine(AppRoot, "versions");
    public string CurrentLink => Path.Combine(AppRoot, "current");
    public string VersionDir(string version) => Path.Combine(VersionsDir, version);
    public string StagingDir(string version) => VersionDir(version) + ".staging";
    public string DownloadsDir => Path.Combine(StateDir, "downloads");
    public string PendingFile => Path.Combine(StateDir, "pending.json");
    public string ApplyFile => Path.Combine(StateDir, "apply.json");
    public string QuarantineFile => Path.Combine(StateDir, "quarantine.json");
    public string SequenceFile => Path.Combine(StateDir, "sequence.txt");
    public string StatusFile => Path.Combine(StateDir, "status.json");
    public string RestartIntentFile => Path.Combine(StateDir, "restart-intent");
}

/// <summary>Versioned side-by-side layout: <c>versions\&lt;ver&gt;</c> plus a <c>current</c> junction.</summary>
public sealed class VersionLayout
{
    private readonly UpdaterPaths _paths;
    private readonly IJunction _junction;

    public VersionLayout(UpdaterPaths paths, IJunction junction)
    {
        _paths = paths;
        _junction = junction;
    }

    public string? CurrentVersion()
    {
        var target = _junction.GetTarget(_paths.CurrentLink);
        return target is null ? null : Path.GetFileName(target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    public bool IsStaged(string version) => Directory.Exists(_paths.VersionDir(version));

    /// <summary>Unpacks a payload zip into <c>versions\&lt;ver&gt;</c> without touching the running version.</summary>
    public void Stage(string version, string zipPath)
    {
        EnsureSafeVersion(version);
        var staging = _paths.StagingDir(version);
        var final = _paths.VersionDir(version);
        Directory.CreateDirectory(_paths.VersionsDir);

        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);

        Directory.CreateDirectory(staging);
        try
        {
            ExtractSafely(zipPath, staging);
            if (Directory.Exists(final))
                Directory.Delete(final, recursive: true);

            Directory.Move(staging, final);
        }
        catch
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);

            throw;
        }
    }

    /// <summary>Points <c>current</c> at <paramref name="version"/>. Services must be stopped. Restores the old link on failure.</summary>
    public void Swap(string version)
    {
        EnsureSafeVersion(version);
        var target = _paths.VersionDir(version);
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException($"Version {version} is not staged.");

        var previous = _junction.GetTarget(_paths.CurrentLink);
        if (Directory.Exists(_paths.CurrentLink))
            _junction.Remove(_paths.CurrentLink);

        try
        {
            _junction.Create(_paths.CurrentLink, target);
        }
        catch
        {
            if (previous is not null && !Directory.Exists(_paths.CurrentLink))
                _junction.Create(_paths.CurrentLink, previous);

            throw;
        }
    }

    /// <summary>Removes every version directory except those in <paramref name="keep"/>.</summary>
    public void Prune(IReadOnlyCollection<string> keep)
    {
        if (!Directory.Exists(_paths.VersionsDir))
            return;

        foreach (var directory in Directory.EnumerateDirectories(_paths.VersionsDir))
        {
            var name = Path.GetFileName(directory);
            if (!keep.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (IOException ex) { AppLogger.Warn("Updater", $"Could not remove old version {name}: {ex.Message}"); }
            }
        }
    }

    private static void EnsureSafeVersion(string version)
    {
        if (!Version.TryParse(version, out _) || version.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid version '{version}'.", nameof(version));
    }

    private static void ExtractSafely(string zipPath, string destination)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var path = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Payload entry escapes the target directory: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(path);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: true);
        }
    }
}
