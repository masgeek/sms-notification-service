using System.Net.Http;
using System.Security.Cryptography;

namespace FeeSyncer.Shared;

public enum StageOutcome
{
    UpToDate,
    Staged,
    AlreadyPending,
    Skipped,
    Failed,
}

public sealed record StageResult(StageOutcome Outcome, string Message, PendingUpdate? Pending = null);

public sealed record UpdaterIdentity(
    string InstalledVersion,
    UpdateInstallerFlavor Flavor,
    int? RuntimeMajor,
    string UpdaterVersion,
    string MachineId);

/// <summary>
/// Check and stage: fetch the signed manifest, apply policy, download and verify the payload zip and unpack it
/// beside the running version. Never touches running services. Unsigned manifests are always refused here:
/// the silent path must not run without signature verification.
/// </summary>
public sealed class UpdaterEngine
{
    private const long MaxPayloadBytes = 1L * 1024 * 1024 * 1024;
    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxSignatureBytes = 4096;

    private readonly HttpClient _http;
    private readonly ManifestSignatureVerifier _verifier;
    private readonly UpdateStateStore _state;
    private readonly VersionLayout _layout;
    private readonly UpdaterPaths _paths;
    private readonly Func<DateTimeOffset> _now;
    private readonly IReadOnlyList<string> _manifestUrls;
    private readonly Func<string, Version?>? _readTrayVersion;

    public UpdaterEngine(
        HttpClient http,
        ManifestSignatureVerifier verifier,
        UpdateStateStore state,
        VersionLayout layout,
        UpdaterPaths paths,
        Func<DateTimeOffset>? now = null,
        IReadOnlyList<string>? manifestUrls = null,
        Func<string, Version?>? readTrayVersion = null)
    {
        _http = http;
        _verifier = verifier;
        _state = state;
        _layout = layout;
        _paths = paths;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _manifestUrls = manifestUrls ?? [UpdateChecker.PrimaryManifestUrl, UpdateChecker.FallbackManifestUrl];
        _readTrayVersion = readTrayVersion;
    }

    public async Task<StageResult> CheckAndStageAsync(UpdaterSettings settings, UpdaterIdentity identity, CancellationToken ct)
    {
        if (_verifier.KeyCount == 0)
            return new StageResult(StageOutcome.Skipped, "No update signing key is pinned in this build; silent updates are disabled.");

        FetchedManifest? fetched = null;
        Exception? lastError = null;

        // A LAN or USB folder is only a source of bytes: its manifest still has to verify against the pinned keys.
        if (!string.IsNullOrWhiteSpace(settings.LocalSourcePath))
        {
            try
            {
                fetched = LoadLocalManifest(settings.LocalSourcePath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                AppLogger.Warn("Updater", $"Local update source ignored: {ex.Message}");
            }
        }

        foreach (var url in _manifestUrls)
        {
            try
            {
                var remote = await FetchVerifiedManifestAsync(url, ct).ConfigureAwait(false);
                if (fetched is null || remote.Manifest.Sequence >= fetched.Manifest.Sequence)
                    fetched = remote;

                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException)
            {
                lastError = ex;
                AppLogger.Warn("Updater", $"Manifest source {new Uri(url).Host} rejected: {ex.Message}");
            }
        }

        if (fetched is null)
            return new StageResult(StageOutcome.Failed, $"No valid manifest: {lastError?.Message}");

        var manifest = fetched.Manifest;

        var context = new UpdateContext(
            identity.InstalledVersion,
            _state.LoadSequence(),
            identity.Flavor,
            identity.RuntimeMajor,
            identity.UpdaterVersion,
            identity.MachineId,
            _now());
        var policy = new UpdatePolicySettings
        {
            Channel = settings.Channel,
            PinnedVersion = settings.PinnedVersion,
            MaxVersion = settings.MaxVersion,
        };

        // A staged update that was since paused, blocked or quarantined must not be applied.
        if (_state.LoadPending() is { } staged)
        {
            var current = manifest.ResolveChannel(settings.Channel);
            var revoked = current is not null &&
                (current.Paused || current.BlockedVersions?.Contains(staged.Version, StringComparer.OrdinalIgnoreCase) == true);
            if (revoked || _state.LoadQuarantine().Contains(staged.Version))
            {
                AppLogger.Warn("Updater", $"Dropping staged {staged.Version}: it was paused, blocked or quarantined.");
                _state.ClearPending();
            }
        }

        var decision = UpdatePolicy.Evaluate(manifest, context, policy);
        if (decision.Outcome == UpdateOutcome.Rejected)
            return new StageResult(StageOutcome.Failed, decision.Reason);

        _state.SaveSequence(Math.Max(context.LastSeenSequence, manifest.Sequence));

        // The Tray updates on its own track: no service restart, so no busy gate or maintenance window.
        if ((decision.Release ?? manifest.ResolveChannel(settings.Channel)) is { } trayRelease)
            await StageTrayAsync(trayRelease, identity, settings, ct).ConfigureAwait(false);

        if (decision.Outcome == UpdateOutcome.UpToDate)
            return new StageResult(StageOutcome.UpToDate, decision.Reason);

        if (!decision.ShouldUpdate || decision.Release is not { } release)
            return new StageResult(StageOutcome.Skipped, decision.Reason);

        var version = release.Version?.TrimStart('v');
        if (!Version.TryParse(version, out _))
            return new StageResult(StageOutcome.Failed, "The release has no valid version.");

        if (release.RequiresInstaller)
            return new StageResult(StageOutcome.Skipped, $"{version} requires the full installer; it is not applied silently.");

        if (_state.LoadQuarantine().Contains(version))
            return new StageResult(StageOutcome.Skipped, $"{version} is quarantined after a failed update.");

        var pending = _state.LoadPending();
        if (pending?.Version == version)
            return new StageResult(StageOutcome.AlreadyPending, $"{version} is already staged.", pending);

        var flavorPayload = identity.Flavor == UpdateInstallerFlavor.Framework
            ? release.Payloads?.Framework
            : release.Payloads?.SelfContained;
        if ((flavorPayload ?? release.Payload) is not { } payload)
            return new StageResult(StageOutcome.Skipped, $"{version} has no payload; only the installer is published.");

        var mirrorTarget = string.IsNullOrWhiteSpace(settings.MirrorPublishPath) ? null : settings.MirrorPublishPath;
        try
        {
            // Cheapest first: a payload already on the LAN or USB folder, then a small delta, then the full download.
            // A machine that seeds a mirror needs the full zip, so it skips the delta.
            var zip = await TryLocalPayloadAsync(settings.LocalSourcePath, payload, version, ct).ConfigureAwait(false);
            var stagedByDelta = false;
            if (zip is null && mirrorTarget is null)
                stagedByDelta = await TryStageDeltaAsync(release, payload, identity, version, ct).ConfigureAwait(false);

            if (!stagedByDelta)
            {
                zip ??= await DownloadArtifactAsync(payload.Url, payload.Size, payload.Sha256, version, $"payload-{version}.zip", ct).ConfigureAwait(false);
                try
                {
                    _layout.Stage(version, zip);
                    if (mirrorTarget is not null)
                        PublishToMirror(mirrorTarget, fetched, payload, version, zip);
                }
                finally
                {
                    TryDelete(zip);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException or IOException)
        {
            return new StageResult(StageOutcome.Failed, $"Could not stage {version}: {ex.Message}");
        }

        pending = new PendingUpdate(version, identity.InstalledVersion, _now(), release.Urgent, TrimNotes(release.Notes));
        _state.SavePending(pending);
        return new StageResult(StageOutcome.Staged, $"Staged {version}.", pending);
    }

    // Unpacks a newer Tray build next to the versioned layout. The running Tray notices it and restarts into it; a build that
    // fails to start is skipped by the launcher, so a bad Tray release cannot lock anyone out. Never throws.
    private async Task StageTrayAsync(ChannelRelease release, UpdaterIdentity identity, UpdaterSettings settings, CancellationToken ct)
    {
        try
        {
            var payload = identity.Flavor == UpdateInstallerFlavor.Framework ? release.TrayPayloads?.Framework : release.TrayPayloads?.SelfContained;
            var version = (payload?.Version ?? release.Version)?.TrimStart('v');
            if (payload is null || release.Paused || !Version.TryParse(version, out var parsedTarget))
                return;

            var target = TrayComponent.Normalize(parsedTarget);

            if (release.BlockedVersions?.Contains(version!, StringComparer.OrdinalIgnoreCase) == true)
                return;

            if (settings.PinnedVersion is not null && Version.TryParse(settings.PinnedVersion, out var pinned) && target != pinned)
                return;

            if (settings.MaxVersion is not null && Version.TryParse(settings.MaxVersion, out var ceiling) && target > ceiling)
                return;

            if (UpdatePolicy.RolloutBucket(identity.MachineId, $"tray-{target}") >= Math.Clamp(release.RolloutPercent, 0, 100))
                return;

            // Without the launcher nothing would ever start a staged Tray build, so do not download one.
            if (!File.Exists(TrayComponent.LauncherPath(_paths.AppRoot)))
                return;

            var highest = TrayComponent.Highest(_paths.AppRoot, _readTrayVersion);
            if (highest is not null && target <= highest)
                return;

            var zip = await DownloadArtifactAsync(payload.Url, payload.Size, payload.Sha256, version!, $"tray-{version}.zip", ct).ConfigureAwait(false);
            try
            {
                TrayComponent.Stage(_paths.AppRoot, version!, zip);
                TrayComponent.Prune(_paths.AppRoot);
                AppLogger.Info("Updater", $"Tray {version} is installed (it was {(highest is null ? "not found" : highest.ToString())}); a running Tray restarts into it when idle.");
            }
            finally
            {
                TryDelete(zip);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn("Updater", $"Tray update skipped: {ex.Message}");
        }
    }

    private sealed record FetchedManifest(SignedUpdateManifest Manifest, byte[] Bytes, byte[] Signature);

    private async Task<FetchedManifest> FetchVerifiedManifestAsync(string url, CancellationToken ct)
    {
        var manifestBytes = await GetBytesAsync(url, MaxManifestBytes, ct).ConfigureAwait(false);
        var signature = await GetBytesAsync(url + ".sig", MaxSignatureBytes, ct).ConfigureAwait(false);
        return VerifyAndParse(manifestBytes, signature);
    }

    private FetchedManifest VerifyAndParse(byte[] manifestBytes, byte[] signature)
    {
        if (!_verifier.Verify(manifestBytes, signature))
            throw new InvalidDataException("The manifest signature is invalid.");

        return new FetchedManifest(SignedUpdateManifestParser.Parse(manifestBytes), manifestBytes, signature);
    }

    private FetchedManifest? LoadLocalManifest(string root)
    {
        var manifestPath = Path.Combine(root, "latest.json");
        var signaturePath = manifestPath + ".sig";
        if (!File.Exists(manifestPath) || !File.Exists(signaturePath))
            return null;

        if (new FileInfo(manifestPath).Length > MaxManifestBytes || new FileInfo(signaturePath).Length > MaxSignatureBytes)
            throw new InvalidDataException("The local manifest is too large.");

        return VerifyAndParse(File.ReadAllBytes(manifestPath), File.ReadAllBytes(signaturePath));
    }

    private static string? TrimNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
            return null;

        var trimmed = notes.Trim();
        return trimmed.Length <= ChannelRelease.MaxNotesLength ? trimmed : trimmed[..ChannelRelease.MaxNotesLength];
    }

    private async Task<string?> TryLocalPayloadAsync(string? root, ManifestArtifact payload, string version, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(root) || !Uri.TryCreate(payload.Url, UriKind.Absolute, out var uri))
            return null;

        // Only the file name is taken from the signed URL; the signed size and hash decide whether the file is accepted.
        var name = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrEmpty(name) || name.Contains("..", StringComparison.Ordinal))
            return null;

        foreach (var candidate in new[] { Path.Combine(root, version, name), Path.Combine(root, name) })
        {
            if (!File.Exists(candidate))
                continue;

            Directory.CreateDirectory(_paths.DownloadsDir);
            var copy = Path.Combine(_paths.DownloadsDir, $"payload-{version}.zip");
            try
            {
                File.Copy(candidate, copy, overwrite: true);
                await VerifyFileAsync(copy, payload.Size, ParseHash(payload.Sha256), "local payload", ct).ConfigureAwait(false);
                AppLogger.Info("Updater", $"Using {version} payload from the local source.");
                return copy;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
                AppLogger.Warn("Updater", $"Local payload {candidate} rejected: {ex.Message}");
                TryDelete(copy);
            }
        }

        return null;
    }

    private async Task<bool> TryStageDeltaAsync(ChannelRelease release, ManifestArtifact full, UpdaterIdentity identity, string version, CancellationToken ct)
    {
        var deltas = identity.Flavor == UpdateInstallerFlavor.Framework ? release.Deltas?.Framework : release.Deltas?.SelfContained;
        var delta = deltas?.FirstOrDefault(d => string.Equals(d.From, identity.InstalledVersion, StringComparison.OrdinalIgnoreCase));
        if (delta is null || !_layout.IsStaged(identity.InstalledVersion))
            return false;

        // A delta that is nearly as large as the full payload is not worth the extra moving parts.
        if (full.Size is { } fullSize && delta.Size is { } deltaSize && deltaSize >= fullSize * 8 / 10)
            return false;

        string? zip = null;
        try
        {
            zip = await DownloadArtifactAsync(delta.Url, delta.Size, delta.Sha256, version, $"delta-{identity.InstalledVersion}-to-{version}.zip", ct).ConfigureAwait(false);
            _layout.StageDelta(version, identity.InstalledVersion, zip);
            AppLogger.Info("Updater", $"Staged {version} from a {delta.Size / 1024 / 1024} MB delta against {identity.InstalledVersion}.");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException or IOException)
        {
            AppLogger.Warn("Updater", $"Delta for {version} failed ({ex.Message}); using the full payload.");
            return false;
        }
        finally
        {
            if (zip is not null)
                TryDelete(zip);
        }
    }

    // Copies a verified payload and manifest to a share so other machines can update from the LAN.
    private void PublishToMirror(string root, FetchedManifest fetched, ManifestArtifact payload, string version, string zipPath)
    {
        try
        {
            var name = Uri.TryCreate(payload.Url, UriKind.Absolute, out var uri) ? Path.GetFileName(uri.AbsolutePath) : $"payload-{version}.zip";
            var versionDir = Path.Combine(root, version);
            Directory.CreateDirectory(versionDir);
            var destination = Path.Combine(versionDir, name);
            if (!File.Exists(destination) || new FileInfo(destination).Length != new FileInfo(zipPath).Length)
            {
                var temp = destination + ".tmp";
                File.Copy(zipPath, temp, overwrite: true);
                File.Move(temp, destination, overwrite: true);
            }

            // Never replace a newer manifest on the share with an older one.
            var manifestPath = Path.Combine(root, "latest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    if (SignedUpdateManifestParser.Parse(File.ReadAllBytes(manifestPath)).Sequence >= fetched.Manifest.Sequence)
                        return;
                }
                catch (InvalidDataException)
                {
                    // An unreadable manifest on the share is simply replaced.
                }
            }

            var manifestTemp = manifestPath + ".tmp";
            var signatureTemp = manifestPath + ".sig.tmp";
            File.WriteAllBytes(manifestTemp, fetched.Bytes);
            File.WriteAllBytes(signatureTemp, fetched.Signature);
            File.Move(signatureTemp, manifestPath + ".sig", overwrite: true);
            File.Move(manifestTemp, manifestPath, overwrite: true);
            AppLogger.Info("Updater", $"Published {version} to the mirror folder.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn("Updater", $"Could not publish to the mirror folder: {ex.Message}");
        }
    }

    private static byte[] ParseHash(string? sha256)
    {
        try
        {
            var hash = Convert.FromHexString(sha256 ?? string.Empty);
            if (hash.Length == 32)
                return hash;
        }
        catch (FormatException)
        {
        }

        throw new InvalidOperationException("The artifact has no valid SHA-256.");
    }

    private static async Task VerifyFileAsync(string path, long? expectedSize, byte[] expectedHash, string label, CancellationToken ct)
    {
        if (expectedSize is null or <= 0 or > MaxPayloadBytes)
            throw new InvalidOperationException($"The {label} has no valid size.");

        if (new FileInfo(path).Length != expectedSize)
            throw new InvalidDataException($"The {label} size does not match the signed size.");

        await using var verify = File.OpenRead(path);
        var actual = await SHA256.HashDataAsync(verify, ct).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actual, expectedHash))
            throw new InvalidDataException($"The {label} SHA-256 does not match the signed value.");
    }

    private async Task<byte[]> GetBytesAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("FeeSyncer-Updater/1.0");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException($"{url} is larger than {maxBytes} bytes.");

        // Chunked responses have no Content-Length, so the limit is enforced while reading too.
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidDataException($"{url} is larger than {maxBytes} bytes.");

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private async Task<string> DownloadArtifactAsync(string? url, long? size, string? sha256, string version, string fileName, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !TrustedUpdateSource.IsTrustedPayload(uri, version))
            throw new InvalidOperationException("The payload URL is not from a trusted update source.");

        if (size is null or <= 0 or > MaxPayloadBytes)
            throw new InvalidOperationException("The payload has no valid size.");

        var expectedHash = ParseHash(sha256);

        Directory.CreateDirectory(_paths.DownloadsDir);
        var destination = Path.Combine(_paths.DownloadsDir, fileName);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("FeeSyncer-Updater/1.0");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > size)
                        throw new InvalidDataException("The payload is larger than the signed size.");

                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                if (total != size)
                    throw new InvalidDataException("The payload size does not match the signed size.");
            }

            await VerifyFileAsync(destination, size, expectedHash, "payload", ct).ConfigureAwait(false);
            return destination;
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* best effort */ }
    }
}
