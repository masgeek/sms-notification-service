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

    private readonly HttpClient _http;
    private readonly ManifestSignatureVerifier _verifier;
    private readonly UpdateStateStore _state;
    private readonly VersionLayout _layout;
    private readonly UpdaterPaths _paths;
    private readonly Func<DateTimeOffset> _now;
    private readonly IReadOnlyList<string> _manifestUrls;

    public UpdaterEngine(
        HttpClient http,
        ManifestSignatureVerifier verifier,
        UpdateStateStore state,
        VersionLayout layout,
        UpdaterPaths paths,
        Func<DateTimeOffset>? now = null,
        IReadOnlyList<string>? manifestUrls = null)
    {
        _http = http;
        _verifier = verifier;
        _state = state;
        _layout = layout;
        _paths = paths;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _manifestUrls = manifestUrls ?? [UpdateChecker.PrimaryManifestUrl, UpdateChecker.FallbackManifestUrl];
    }

    public async Task<StageResult> CheckAndStageAsync(UpdaterSettings settings, UpdaterIdentity identity, CancellationToken ct)
    {
        if (_verifier.KeyCount == 0)
            return new StageResult(StageOutcome.Skipped, "No update signing key is pinned in this build; silent updates are disabled.");

        SignedUpdateManifest? manifest = null;
        Exception? lastError = null;
        foreach (var url in _manifestUrls)
        {
            try
            {
                manifest = await FetchVerifiedManifestAsync(url, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException)
            {
                lastError = ex;
                AppLogger.Warn("Updater", $"Manifest source {new Uri(url).Host} rejected: {ex.Message}");
            }
        }

        if (manifest is null)
            return new StageResult(StageOutcome.Failed, $"No valid manifest: {lastError?.Message}");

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

        try
        {
            var zip = await DownloadPayloadAsync(payload, version, ct).ConfigureAwait(false);
            try
            {
                _layout.Stage(version, zip);
            }
            finally
            {
                TryDelete(zip);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException or IOException)
        {
            return new StageResult(StageOutcome.Failed, $"Could not stage {version}: {ex.Message}");
        }

        pending = new PendingUpdate(version, identity.InstalledVersion, _now(), release.Urgent);
        _state.SavePending(pending);
        return new StageResult(StageOutcome.Staged, $"Staged {version}.", pending);
    }

    private async Task<SignedUpdateManifest> FetchVerifiedManifestAsync(string url, CancellationToken ct)
    {
        var manifestBytes = await GetBytesAsync(url, 1024 * 1024, ct).ConfigureAwait(false);
        var signature = await GetBytesAsync(url + ".sig", 4096, ct).ConfigureAwait(false);
        if (!_verifier.Verify(manifestBytes, signature))
            throw new InvalidDataException("The manifest signature is invalid.");

        return SignedUpdateManifestParser.Parse(manifestBytes);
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

    private async Task<string> DownloadPayloadAsync(ManifestArtifact payload, string version, CancellationToken ct)
    {
        if (!Uri.TryCreate(payload.Url, UriKind.Absolute, out var uri) || !TrustedUpdateSource.IsTrustedPayload(uri, version))
            throw new InvalidOperationException("The payload URL is not from a trusted update source.");

        if (payload.Size is null or <= 0 or > MaxPayloadBytes)
            throw new InvalidOperationException("The payload has no valid size.");

        byte[] expectedHash;
        try
        {
            expectedHash = Convert.FromHexString(payload.Sha256 ?? string.Empty);
            if (expectedHash.Length != 32)
                throw new FormatException();
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("The payload has no valid SHA-256.");
        }

        Directory.CreateDirectory(_paths.DownloadsDir);
        var destination = Path.Combine(_paths.DownloadsDir, $"payload-{version}.zip");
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
                    if (total > payload.Size)
                        throw new InvalidDataException("The payload is larger than the signed size.");

                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                if (total != payload.Size)
                    throw new InvalidDataException("The payload size does not match the signed size.");
            }

            await using var verify = File.OpenRead(destination);
            var actual = await SHA256.HashDataAsync(verify, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(actual, expectedHash))
                throw new InvalidDataException("The payload SHA-256 does not match the signed value.");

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
