using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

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
    public string AlertsFile => Path.Combine(StateDir, "alerts.jsonl");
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

    /// <summary>
    /// Builds <c>versions\&lt;ver&gt;</c> from an installed base version plus a delta zip. The result must equal the full payload:
    /// every file listed in <c>delta.json</c> is hash-checked and anything not listed is removed.
    /// </summary>
    public void StageDelta(string version, string baseVersion, string zipPath)
    {
        EnsureSafeVersion(version);
        EnsureSafeVersion(baseVersion);
        var baseDir = _paths.VersionDir(baseVersion);
        if (!Directory.Exists(baseDir))
            throw new DirectoryNotFoundException($"Base version {baseVersion} is not installed.");

        var staging = _paths.StagingDir(version);
        var final = _paths.VersionDir(version);
        Directory.CreateDirectory(_paths.VersionsDir);
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);

        try
        {
            CopyTree(baseDir, staging);
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var manifestEntry = archive.GetEntry(DeltaManifestName)
                    ?? throw new InvalidDataException("The delta has no delta.json.");
                if (manifestEntry.Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("delta.json is too large.");

                DeltaManifest manifest;
                using (var stream = manifestEntry.Open())
                    manifest = JsonSerializer.Deserialize<DeltaManifest>(stream, DeltaJson) ?? throw new InvalidDataException("delta.json is empty.");

                if (!string.Equals(manifest.From, baseVersion, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(manifest.To, version, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The delta is for a different version pair.");
                }

                var files = manifest.Files ?? throw new InvalidDataException("delta.json lists no files.");
                var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                    wanted.Add(RelativeKey(file.Path));

                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith(DeltaFilesPrefix, StringComparison.Ordinal) || entry.Name.Length == 0)
                        continue;

                    var relative = RelativeKey(entry.FullName[DeltaFilesPrefix.Length..]);
                    if (!wanted.Contains(relative))
                        throw new InvalidDataException($"The delta carries an unlisted file: {relative}");

                    var path = ResolveInside(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, overwrite: true);
                }

                foreach (var file in files)
                {
                    var path = ResolveInside(staging, RelativeKey(file.Path));
                    if (!File.Exists(path))
                        throw new InvalidDataException($"The delta result is missing {file.Path}.");

                    if (new FileInfo(path).Length != file.Size)
                        throw new InvalidDataException($"{file.Path} has the wrong size after applying the delta.");

                    using var stream = File.OpenRead(path);
                    var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                    if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"{file.Path} does not match its signed hash after applying the delta.");
                }

                var stagingRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                foreach (var path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(staging, path).Replace('\\', '/');
                    if (!wanted.Contains(relative))
                        File.Delete(path);
                }

                DeleteEmptyDirectories(staging);
            }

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

    private const string DeltaManifestName = "delta.json";
    private const string DeltaFilesPrefix = "files/";
    private static readonly JsonSerializerOptions DeltaJson = new(JsonSerializerDefaults.Web);

    private sealed class DeltaManifest
    {
        public string? From { get; set; }
        public string? To { get; set; }
        public List<DeltaFile>? Files { get; set; }
    }

    private sealed class DeltaFile
    {
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
    }

    // Normalises a delta path and rejects anything that is not a plain relative path.
    private static string RelativeKey(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(normalized) || normalized.Contains(':'))
            throw new InvalidDataException($"Unsafe path in the delta: {path}");

        return normalized;
    }

    private static string ResolveInside(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Delta path escapes the target directory: {relative}");

        return full;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
    }

    private static void DeleteEmptyDirectories(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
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
