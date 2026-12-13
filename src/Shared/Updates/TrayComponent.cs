using System.Diagnostics;
using System.IO.Compression;

// This file is also compiled into FeeSyncer.TrayLauncher (a standalone exe), so it uses only the base class library.
namespace FeeSyncer.Shared;

/// <summary>A Tray build that can be started: the copy bundled with the services, or an independent Tray release.</summary>
public sealed record TrayCandidate(Version Version, string Directory, bool Bundled)
{
    public string ExePath => Path.Combine(Directory, TrayComponent.ExeName);
}

/// <summary>
/// The Tray is updated independently of the services: a Tray release is unpacked next to the versioned layout
/// (<c>tray-releases\&lt;ver&gt;</c>) and the launcher starts the best build that works, falling back to an older one.
/// </summary>
public static class TrayComponent
{
    public const string ExeName = "FeeSyncer.Tray.exe";
    public const string LauncherExeName = "FeeSyncer.TrayLauncher.exe";
    public const string LauncherDirName = "launcher";

    // Not "tray": the flat pre-update layout has a Tray folder and Windows paths are case-insensitive.
    public const string ReleasesDirName = "tray-releases";

    public static string ReleasesDir(string appRoot) => Path.Combine(appRoot, ReleasesDirName);

    public static string ReleaseDir(string appRoot, string version) => Path.Combine(ReleasesDir(appRoot), version);

    public static string BundledDir(string appRoot) => Path.Combine(appRoot, "current", "Tray");

    public static string LauncherPath(string appRoot) => Path.Combine(appRoot, LauncherDirName, LauncherExeName);

    /// <summary>Walks up from a Tray or launcher folder to the install root (the folder that holds <c>launcher</c>).</summary>
    public static string? FindAppRoot(string startDirectory)
    {
        var directory = new DirectoryInfo(startDirectory);
        for (var depth = 0; directory is not null && depth < 6; depth++, directory = directory.Parent)
        {
            if (File.Exists(LauncherPath(directory.FullName)))
                return directory.FullName;
        }

        return null;
    }

    /// <summary>Major.Minor.Build only: file versions are four-part while folder names and the assembly version are three-part, and 5.1.0 &lt; 5.1.0.0 would loop restarts.</summary>
    public static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build));

    public static Version? ReadVersion(string exePath)
    {
        try
        {
            var text = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
            return Version.TryParse(text, out var version) ? Normalize(version) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Every Tray build on disk. <paramref name="readExeVersion"/> exists so tests do not need real executables.</summary>
    public static IReadOnlyList<TrayCandidate> Discover(string appRoot, Func<string, Version?>? readExeVersion = null)
    {
        readExeVersion ??= ReadVersion;
        var found = new List<TrayCandidate>();

        var bundled = BundledDir(appRoot);
        var bundledExe = Path.Combine(bundled, ExeName);
        if (File.Exists(bundledExe) && readExeVersion(bundledExe) is { } bundledVersion)
            found.Add(new TrayCandidate(Normalize(bundledVersion), bundled, Bundled: true));

        var releases = ReleasesDir(appRoot);
        if (Directory.Exists(releases))
        {
            foreach (var directory in Directory.EnumerateDirectories(releases))
            {
                var name = Path.GetFileName(directory);
                if (!name.EndsWith(".staging", StringComparison.OrdinalIgnoreCase) &&
                    Version.TryParse(name, out var version) &&
                    File.Exists(Path.Combine(directory, ExeName)))
                {
                    found.Add(new TrayCandidate(Normalize(version), directory, Bundled: false));
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Start order: newest first, skipping builds this user already saw fail. The bundled build is always kept as the
    /// last resort so there is something to start even when everything else is marked bad.
    /// </summary>
    public static IReadOnlyList<TrayCandidate> Plan(IEnumerable<TrayCandidate> candidates, IReadOnlySet<string> bad)
    {
        var all = candidates.ToList();
        var ordered = all
            .Where(c => !bad.Contains(c.Version.ToString()))
            .OrderByDescending(c => c.Version)
            .ThenByDescending(c => c.Bundled)
            .ToList();

        var bundled = all.FirstOrDefault(c => c.Bundled);
        if (bundled is not null && !ordered.Contains(bundled))
            ordered.Add(bundled);

        return ordered;
    }

    /// <summary>Highest Tray version installed, bundled or not.</summary>
    public static Version? Highest(string appRoot, Func<string, Version?>? readExeVersion = null) =>
        Discover(appRoot, readExeVersion).Select(c => c.Version).DefaultIfEmpty().Max();

    /// <summary>Unpacks a verified Tray payload into <c>tray-releases\&lt;ver&gt;</c>; a half-written folder never becomes visible.</summary>
    public static void Stage(string appRoot, string version, string zipPath)
    {
        if (!Version.TryParse(version, out _) || version.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid version '{version}'.", nameof(version));

        var final = ReleaseDir(appRoot, version);
        var staging = final + ".staging";
        Directory.CreateDirectory(ReleasesDir(appRoot));
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);

        Directory.CreateDirectory(staging);
        try
        {
            ExtractSafely(zipPath, staging);
            if (!File.Exists(Path.Combine(staging, ExeName)))
                throw new InvalidDataException($"The Tray payload has no {ExeName}.");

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

    /// <summary>Keeps the newest <paramref name="keep"/> Tray releases (the previous one is the launcher's fallback).</summary>
    public static void Prune(string appRoot, int keep = 2)
    {
        var releases = ReleasesDir(appRoot);
        if (!Directory.Exists(releases))
            return;

        var stale = Directory.EnumerateDirectories(releases)
            .Select(d => (Directory: d, Parsed: Version.TryParse(Path.GetFileName(d), out var v) ? Normalize(v) : null))
            .Where(x => x.Parsed is not null)
            .OrderByDescending(x => x.Parsed)
            .Skip(Math.Max(1, keep));

        foreach (var (directory, _) in stale)
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use by a running Tray; next pass */ }
        }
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

/// <summary>Tray builds that failed to start for this Windows user (a plain text file, one version per line).</summary>
public sealed class TrayBadList
{
    private readonly string _path;

    public TrayBadList(string path) => _path = path;

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FeeSyncer", "tray-bad.txt");

    public IReadOnlySet<string> Load()
    {
        try
        {
            return File.Exists(_path)
                ? File.ReadAllLines(_path).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Add(string version)
    {
        try
        {
            var all = Load().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (all.Add(version))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllLines(_path, all.Order(StringComparer.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the list the launcher would retry the same build next time; that is acceptable.
        }
    }
}

public enum TrayLaunchOutcome
{
    /// <summary>A build was still running after the grace period.</summary>
    Started,

    /// <summary>The Tray exited cleanly (the user chose Exit); nothing to repair.</summary>
    ExitedNormally,

    /// <summary>Every candidate failed to start.</summary>
    AllFailed,
}

public interface ITrayProcess
{
    bool WaitForExit(TimeSpan timeout);

    int ExitCode { get; }
}

/// <summary>Starts candidates in order until one survives the grace period; a build that dies early is marked bad.</summary>
public sealed class TrayLaunchSupervisor
{
    private readonly Func<TrayCandidate, ITrayProcess> _start;
    private readonly Action<string> _markBad;
    private readonly Action<string> _log;

    public TrayLaunchSupervisor(Func<TrayCandidate, ITrayProcess> start, Action<string> markBad, Action<string> log)
    {
        _start = start;
        _markBad = markBad;
        _log = log;
    }

    public TrayLaunchOutcome Run(IReadOnlyList<TrayCandidate> plan, TimeSpan grace)
    {
        foreach (var candidate in plan)
        {
            ITrayProcess process;
            try
            {
                process = _start(candidate);
            }
            catch (Exception ex)
            {
                _log($"Could not start Tray {candidate.Version}: {ex.Message}");
                Reject(candidate);
                continue;
            }

            if (!process.WaitForExit(grace))
            {
                _log($"Tray {candidate.Version} is running.");
                return TrayLaunchOutcome.Started;
            }

            if (process.ExitCode == 0)
            {
                _log($"Tray {candidate.Version} exited normally.");
                return TrayLaunchOutcome.ExitedNormally;
            }

            _log($"Tray {candidate.Version} exited with code {process.ExitCode} during startup.");
            Reject(candidate);
        }

        return TrayLaunchOutcome.AllFailed;
    }

    // The bundled build is the last resort and is never blacklisted.
    private void Reject(TrayCandidate candidate)
    {
        if (!candidate.Bundled)
            _markBad(candidate.Version.ToString());
    }
}
