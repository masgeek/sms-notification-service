using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

internal static class DeltaTestZip
{
    public static string Sha(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>A delta zip: delta.json lists every target file; <paramref name="carried"/> are the files shipped in it.</summary>
    public static byte[] Make(string from, string to, (string Path, string Content)[] target, (string Path, string Content)[] carried, string? jsonOverride = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var json = jsonOverride ?? JsonSerializer.Serialize(new
            {
                from,
                to,
                files = target.Select(f => new { path = f.Path, sha256 = Sha(f.Content), size = Encoding.UTF8.GetByteCount(f.Content) }),
            });
            Write(archive, "delta.json", json);
            foreach (var (path, content) in carried)
                Write(archive, "files/" + path, content);
        }

        return stream.ToArray();
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}

public sealed class VersionLayoutDeltaTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;
    private readonly VersionLayout _layout;

    public VersionLayoutDeltaTests()
    {
        _paths = new UpdaterPaths(Path.Combine(_root, "app"), Path.Combine(_root, "state"));
        _layout = new VersionLayout(_paths, new WindowsJunction());
        var baseDir = _paths.VersionDir("1.0.0");
        Directory.CreateDirectory(Path.Combine(baseDir, "Agent"));
        File.WriteAllText(Path.Combine(baseDir, "keep.txt"), "same");
        File.WriteAllText(Path.Combine(baseDir, "change.txt"), "old");
        File.WriteAllText(Path.Combine(baseDir, "gone.txt"), "removed in 2.0.0");
        File.WriteAllText(Path.Combine(baseDir, "Agent", "gone.dll"), "removed too");
    }

    public void Dispose() => TestDirs.Delete(_root);

    private string Zip(byte[] bytes)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void StageDelta_Builds_The_Target_From_The_Base_Plus_Changes()
    {
        var zip = Zip(DeltaTestZip.Make("1.0.0", "2.0.0",
            [("keep.txt", "same"), ("change.txt", "new"), ("added.txt", "fresh")],
            [("change.txt", "new"), ("added.txt", "fresh")]));

        _layout.StageDelta("2.0.0", "1.0.0", zip);

        var dir = _paths.VersionDir("2.0.0");
        File.ReadAllText(Path.Combine(dir, "keep.txt")).Should().Be("same");
        File.ReadAllText(Path.Combine(dir, "change.txt")).Should().Be("new");
        File.ReadAllText(Path.Combine(dir, "added.txt")).Should().Be("fresh");
        File.Exists(Path.Combine(dir, "gone.txt")).Should().BeFalse("files that are not in the target are removed");
        Directory.Exists(Path.Combine(dir, "Agent")).Should().BeFalse("directories left empty are removed");
        File.ReadAllText(Path.Combine(_paths.VersionDir("1.0.0"), "change.txt")).Should().Be("old", "the base version is untouched");
        Directory.Exists(_paths.StagingDir("2.0.0")).Should().BeFalse();
    }

    [Fact]
    public void StageDelta_Rejects_A_File_That_Does_Not_Match_Its_Hash()
    {
        // delta.json claims "new" but the zip carries "tampered".
        var json = JsonSerializer.Serialize(new
        {
            from = "1.0.0",
            to = "2.0.0",
            files = new[] { new { path = "change.txt", sha256 = DeltaTestZip.Sha("new"), size = 3 } },
        });
        var zip = Zip(DeltaTestZip.Make("1.0.0", "2.0.0", [], [("change.txt", "evl")], json));

        var act = () => _layout.StageDelta("2.0.0", "1.0.0", zip);

        act.Should().Throw<InvalidDataException>().WithMessage("*hash*");
        Directory.Exists(_paths.VersionDir("2.0.0")).Should().BeFalse();
        Directory.Exists(_paths.StagingDir("2.0.0")).Should().BeFalse();
    }

    [Fact]
    public void StageDelta_Rejects_A_Delta_Missing_A_Listed_File()
    {
        var zip = Zip(DeltaTestZip.Make("1.0.0", "2.0.0", [("keep.txt", "same"), ("added.txt", "fresh")], []));

        var act = () => _layout.StageDelta("2.0.0", "1.0.0", zip);

        act.Should().Throw<InvalidDataException>().WithMessage("*added.txt*");
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("C:/evil.txt")]
    public void StageDelta_Rejects_Paths_That_Escape_The_Version_Folder(string path)
    {
        var json = JsonSerializer.Serialize(new
        {
            from = "1.0.0",
            to = "2.0.0",
            files = new[] { new { path, sha256 = DeltaTestZip.Sha("x"), size = 1 } },
        });
        var zip = Zip(DeltaTestZip.Make("1.0.0", "2.0.0", [], [], json));

        var act = () => _layout.StageDelta("2.0.0", "1.0.0", zip);

        act.Should().Throw<InvalidDataException>();
        File.Exists(Path.Combine(_root, "evil.txt")).Should().BeFalse();
    }

    [Fact]
    public void StageDelta_Rejects_A_Delta_For_Another_Version_Pair()
    {
        var zip = Zip(DeltaTestZip.Make("0.9.0", "2.0.0", [("keep.txt", "same")], []));

        var act = () => _layout.StageDelta("2.0.0", "1.0.0", zip);

        act.Should().Throw<InvalidDataException>().WithMessage("*different version pair*");
    }

    [Fact]
    public void StageDelta_Needs_The_Base_Version_To_Be_Installed()
    {
        var zip = Zip(DeltaTestZip.Make("0.5.0", "2.0.0", [], []));

        var act = () => _layout.StageDelta("2.0.0", "0.5.0", zip);

        act.Should().Throw<DirectoryNotFoundException>();
    }
}

public sealed class UpdaterEngineExtrasTests : IDisposable
{
    private const string ManifestUrl = "https://s3.munywele.co.ke/fee-syncer/latest.json";
    private const string PayloadUrl = "https://s3.munywele.co.ke/fee-syncer/2.0.0/FeeSyncer-Payload-2.0.0.zip";
    private const string DeltaUrl = "https://s3.munywele.co.ke/fee-syncer/2.0.0/FeeSyncer-Delta-1.0.0-to-2.0.0.zip";

    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;
    private readonly UpdateStateStore _state;
    private readonly VersionLayout _layout;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string, byte[]> _remote = [];
    private readonly List<string> _requested = [];
    private readonly UpdaterIdentity _identity = new("1.0.0", UpdateInstallerFlavor.SelfContained, null, "1.0.0", "machine-1");

    private static readonly (string Path, string Content)[] Target = [("keep.txt", "same"), ("change.txt", "new")];

    public UpdaterEngineExtrasTests()
    {
        _paths = new UpdaterPaths(Path.Combine(_root, "app"), Path.Combine(_root, "state"));
        _state = new UpdateStateStore(_paths);
        _layout = new VersionLayout(_paths, new WindowsJunction());
    }

    public void Dispose()
    {
        _key.Dispose();
        TestDirs.Delete(_root);
    }

    private static byte[] FullZip()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in Target)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    private (byte[] Manifest, byte[] Signature, byte[] Payload) BuildManifest(long sequence = 100, byte[]? delta = null, string? notes = null)
    {
        var payload = FullZip();
        object channel = new
        {
            version = "2.0.0",
            publishedAt = Now.AddMinutes(-5),
            notes,
            payload = new { url = PayloadUrl, sha256 = Convert.ToHexString(SHA256.HashData(payload)), size = payload.Length },
            deltas = delta is null ? null : new
            {
                selfContained = new[]
                {
                    new { from = "1.0.0", url = DeltaUrl, sha256 = Convert.ToHexString(SHA256.HashData(delta)), size = delta.Length },
                },
            },
        };
        var manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schema = 2,
            sequence,
            issuedAt = Now.AddMinutes(-5),
            expiresAt = Now.AddDays(30),
            channels = new { stable = channel },
        }));
        return (manifest, _key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), payload);
    }

    private void PublishRemote(byte[] manifest, byte[] signature, byte[]? payload, byte[]? delta = null)
    {
        _remote[ManifestUrl] = manifest;
        _remote[ManifestUrl + ".sig"] = signature;
        if (payload is not null)
            _remote[PayloadUrl] = payload;
        if (delta is not null)
            _remote[DeltaUrl] = delta;
    }

    private UpdaterEngine Create(bool offline = false)
    {
        var http = new HttpClient(new StubHandler(url =>
        {
            _requested.Add(url);
            return !offline && _remote.TryGetValue(url, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        var verifier = new ManifestSignatureVerifier([_key.ExportSubjectPublicKeyInfo()]);
        return new UpdaterEngine(http, verifier, _state, _layout, _paths, () => Now, [ManifestUrl]);
    }

    private void InstallBase()
    {
        var dir = _paths.VersionDir("1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "same");
        File.WriteAllText(Path.Combine(dir, "change.txt"), "old");
        File.WriteAllText(Path.Combine(dir, "stale.txt"), "dropped");
    }

    private string MakeFolder() => Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;

    private static void Seed(string folder, byte[] manifest, byte[] signature, byte[]? payload)
    {
        File.WriteAllBytes(Path.Combine(folder, "latest.json"), manifest);
        File.WriteAllBytes(Path.Combine(folder, "latest.json.sig"), signature);
        if (payload is null)
            return;

        Directory.CreateDirectory(Path.Combine(folder, "2.0.0"));
        File.WriteAllBytes(Path.Combine(folder, "2.0.0", "FeeSyncer-Payload-2.0.0.zip"), payload);
    }

    [Fact]
    public async Task Release_Notes_Are_Carried_Into_The_Pending_Update()
    {
        var (manifest, signature, payload) = BuildManifest(notes: "  Faster sync and a fix for receipts.  ");
        PublishRemote(manifest, signature, payload);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _state.LoadPending()!.Notes.Should().Be("Faster sync and a fix for receipts.");
    }

    [Fact]
    public async Task Very_Long_Release_Notes_Are_Truncated()
    {
        var (manifest, signature, payload) = BuildManifest(notes: new string('x', 10_000));
        PublishRemote(manifest, signature, payload);

        await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        _state.LoadPending()!.Notes!.Length.Should().Be(ChannelRelease.MaxNotesLength);
    }

    [Fact]
    public async Task Stages_From_A_Delta_When_It_Is_Much_Smaller_Than_The_Full_Payload()
    {
        InstallBase();
        // The base also holds big.bin unchanged, so the delta never carries it and stays tiny.
        var big = new string('z', 200_000);
        File.WriteAllText(Path.Combine(_paths.VersionDir("1.0.0"), "big.bin"), big);
        var delta = DeltaTestZip.Make("1.0.0", "2.0.0", [.. Target, ("big.bin", big)], [("change.txt", "new")]);
        var (manifest, signature, payload) = BuildFullWithBig(delta);
        PublishRemote(manifest, signature, payload: null, delta: delta);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _requested.Should().Contain(DeltaUrl).And.NotContain(PayloadUrl);
        File.ReadAllText(Path.Combine(_paths.VersionDir("2.0.0"), "change.txt")).Should().Be("new");
        File.Exists(Path.Combine(_paths.VersionDir("2.0.0"), "stale.txt")).Should().BeFalse();
        Directory.GetFiles(_paths.DownloadsDir).Should().BeEmpty();
    }

    private (byte[] Manifest, byte[] Signature, byte[] Payload) BuildFullWithBig(byte[] delta)
    {
        // A random-ish large entry so the full zip stays large after compression.
        var rng = new Random(7);
        var noise = new byte[200_000];
        rng.NextBytes(noise);
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in Target)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }

            using var entry = archive.CreateEntry("noise.bin", CompressionLevel.NoCompression).Open();
            entry.Write(noise);
        }

        var payload = stream.ToArray();
        var manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schema = 2,
            sequence = 100,
            issuedAt = Now.AddMinutes(-5),
            expiresAt = Now.AddDays(30),
            channels = new
            {
                stable = new
                {
                    version = "2.0.0",
                    publishedAt = Now.AddMinutes(-5),
                    payload = new { url = PayloadUrl, sha256 = Convert.ToHexString(SHA256.HashData(payload)), size = payload.Length },
                    deltas = new
                    {
                        selfContained = new[]
                        {
                            new { from = "1.0.0", url = DeltaUrl, sha256 = Convert.ToHexString(SHA256.HashData(delta)), size = delta.Length },
                        },
                    },
                },
            },
        }));
        return (manifest, _key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), payload);
    }

    [Fact]
    public async Task Falls_Back_To_The_Full_Payload_When_The_Delta_Is_Corrupt()
    {
        InstallBase();
        var good = DeltaTestZip.Make("1.0.0", "2.0.0", Target, [("change.txt", "new")]);
        var (manifest, signature, payload) = BuildFullWithBig(good);
        // Serve different bytes at the delta URL: the signed hash no longer matches.
        PublishRemote(manifest, signature, payload, delta: [.. good.Select(b => (byte)(b ^ 0xFF))]);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _requested.Should().Contain(DeltaUrl).And.Contain(PayloadUrl);
        File.ReadAllText(Path.Combine(_paths.VersionDir("2.0.0"), "change.txt")).Should().Be("new");
    }

    [Fact]
    public async Task Ignores_A_Delta_Built_For_Another_Installed_Version()
    {
        InstallBase();
        var delta = DeltaTestZip.Make("1.0.0", "2.0.0", Target, [("change.txt", "new")]);
        var (manifest, signature, payload) = BuildFullWithBig(delta);
        PublishRemote(manifest, signature, payload, delta);
        var identity = _identity with { InstalledVersion = "1.5.0" };

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _requested.Should().NotContain(DeltaUrl);
        _requested.Should().Contain(PayloadUrl);
    }

    [Fact]
    public async Task Updates_From_A_Local_Folder_With_No_Internet()
    {
        var (manifest, signature, payload) = BuildManifest();
        var folder = MakeFolder();
        Seed(folder, manifest, signature, payload);

        var result = await Create(offline: true).CheckAndStageAsync(
            new UpdaterSettings { LocalSourcePath = folder }, _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        File.ReadAllText(Path.Combine(_paths.VersionDir("2.0.0"), "change.txt")).Should().Be("new");
        _requested.Should().NotContain(PayloadUrl, "the payload came from the local folder");
    }

    [Fact]
    public async Task Takes_The_Payload_From_The_Local_Folder_But_Trusts_Only_The_Signed_Manifest()
    {
        var (manifest, signature, payload) = BuildManifest();
        PublishRemote(manifest, signature, payload);
        var folder = MakeFolder();
        Directory.CreateDirectory(Path.Combine(folder, "2.0.0"));
        File.WriteAllBytes(Path.Combine(folder, "2.0.0", "FeeSyncer-Payload-2.0.0.zip"), payload);

        var result = await Create().CheckAndStageAsync(
            new UpdaterSettings { LocalSourcePath = folder }, _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _requested.Should().NotContain(PayloadUrl);
    }

    [Fact]
    public async Task A_Tampered_Local_Payload_Is_Rejected_And_The_Download_Is_Used()
    {
        var (manifest, signature, payload) = BuildManifest();
        PublishRemote(manifest, signature, payload);
        var folder = MakeFolder();
        Directory.CreateDirectory(Path.Combine(folder, "2.0.0"));
        File.WriteAllBytes(Path.Combine(folder, "2.0.0", "FeeSyncer-Payload-2.0.0.zip"), [.. payload.Select(b => (byte)(b ^ 0x01))]);

        var result = await Create().CheckAndStageAsync(
            new UpdaterSettings { LocalSourcePath = folder }, _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _requested.Should().Contain(PayloadUrl);
        File.ReadAllText(Path.Combine(_paths.VersionDir("2.0.0"), "change.txt")).Should().Be("new");
    }

    [Fact]
    public async Task A_Local_Manifest_With_A_Bad_Signature_Is_Ignored()
    {
        var (manifest, _, payload) = BuildManifest();
        var folder = MakeFolder();
        Seed(folder, manifest, [.. Enumerable.Repeat((byte)1, 70)], payload);

        var result = await Create(offline: true).CheckAndStageAsync(
            new UpdaterSettings { LocalSourcePath = folder }, _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Failed);
        _layout.IsStaged("2.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task Publishes_The_Verified_Manifest_And_Payload_To_The_Mirror_Folder()
    {
        var (manifest, signature, payload) = BuildManifest();
        PublishRemote(manifest, signature, payload);
        var mirror = MakeFolder();

        var result = await Create().CheckAndStageAsync(
            new UpdaterSettings { MirrorPublishPath = mirror }, _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        File.ReadAllBytes(Path.Combine(mirror, "latest.json")).Should().Equal(manifest);
        File.ReadAllBytes(Path.Combine(mirror, "latest.json.sig")).Should().Equal(signature);
        File.ReadAllBytes(Path.Combine(mirror, "2.0.0", "FeeSyncer-Payload-2.0.0.zip")).Should().Equal(payload);
        Directory.GetFiles(mirror, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task A_Mirror_Is_Seeded_Then_Used_By_Another_Machine_Offline()
    {
        var (manifest, signature, payload) = BuildManifest();
        PublishRemote(manifest, signature, payload);
        var mirror = MakeFolder();
        await Create().CheckAndStageAsync(new UpdaterSettings { MirrorPublishPath = mirror }, _identity, CancellationToken.None);

        // A second machine: fresh state, no internet, reads the mirror.
        var other = new UpdaterPaths(Path.Combine(_root, "app2"), Path.Combine(_root, "state2"));
        var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var engine = new UpdaterEngine(
            http,
            new ManifestSignatureVerifier([_key.ExportSubjectPublicKeyInfo()]),
            new UpdateStateStore(other),
            new VersionLayout(other, new WindowsJunction()),
            other,
            () => Now,
            [ManifestUrl]);

        var result = await engine.CheckAndStageAsync(new UpdaterSettings { LocalSourcePath = mirror }, _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        Directory.Exists(other.VersionDir("2.0.0")).Should().BeTrue();
    }

    [Fact]
    public async Task The_Mirror_Keeps_A_Newer_Manifest()
    {
        var (manifest, signature, payload) = BuildManifest(sequence: 100);
        PublishRemote(manifest, signature, payload);
        var mirror = MakeFolder();
        var (newer, newerSig, _) = BuildManifest(sequence: 500);
        File.WriteAllBytes(Path.Combine(mirror, "latest.json"), newer);
        File.WriteAllBytes(Path.Combine(mirror, "latest.json.sig"), newerSig);

        await Create().CheckAndStageAsync(new UpdaterSettings { MirrorPublishPath = mirror }, _identity, CancellationToken.None);

        File.ReadAllBytes(Path.Combine(mirror, "latest.json")).Should().Equal(newer);
    }

    private sealed class StubHandler(Func<string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request.RequestUri!.ToString()));
    }
}

public sealed class UpdateAlerterTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;

    public UpdateAlerterTests() => _paths = new UpdaterPaths(Path.Combine(_root, "app"), Path.Combine(_root, "state"));

    public void Dispose() => TestDirs.Delete(_root);

    private static HttpClient Http(List<(string Url, string Body)> sent, HttpStatusCode status = HttpStatusCode.OK, bool throws = false) =>
        new(new CapturingHandler(sent, status, throws));

    [Fact]
    public async Task Records_The_Alert_In_The_State_Folder()
    {
        var alerter = new UpdateAlerter(_paths, Http([]), "machine-1", () => null, () => Now);

        await alerter.RaiseAsync("rollback", "2.0.0", "Health check failed.", CancellationToken.None);

        var recent = alerter.Recent(10);
        recent.Should().ContainSingle();
        recent[0].Kind.Should().Be("rollback");
        recent[0].Version.Should().Be("2.0.0");
        recent[0].Machine.Should().Be("machine-1");
    }

    [Fact]
    public async Task Posts_To_An_Https_Webhook_With_A_Slack_Compatible_Text_Field()
    {
        var sent = new List<(string Url, string Body)>();
        var alerter = new UpdateAlerter(_paths, Http(sent), "machine-1", () => "https://hooks.example.org/abc", () => Now);

        await alerter.RaiseAsync("quarantined", "2.0.0", "Skipped after 3 failed attempts.", CancellationToken.None);

        sent.Should().ContainSingle();
        sent[0].Url.Should().Be("https://hooks.example.org/abc");
        using var json = JsonDocument.Parse(sent[0].Body);
        json.RootElement.GetProperty("text").GetString().Should().Contain("machine-1").And.Contain("quarantined");
        json.RootElement.GetProperty("kind").GetString().Should().Be("quarantined");
        json.RootElement.GetProperty("version").GetString().Should().Be("2.0.0");
    }

    [Fact]
    public async Task Never_Posts_To_A_Plain_Http_Webhook()
    {
        var sent = new List<(string Url, string Body)>();
        var alerter = new UpdateAlerter(_paths, Http(sent), "machine-1", () => "http://hooks.example.org/abc", () => Now);

        await alerter.RaiseAsync("rollback", "2.0.0", "x", CancellationToken.None);

        sent.Should().BeEmpty();
        alerter.Recent(10).Should().ContainSingle("the alert is still recorded locally");
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.InternalServerError)]
    public async Task A_Failing_Webhook_Does_Not_Break_The_Caller(bool throws, HttpStatusCode status)
    {
        var alerter = new UpdateAlerter(_paths, Http([], status, throws), "machine-1", () => "https://hooks.example.org/abc", () => Now);

        var act = async () => await alerter.RaiseAsync("rollback", "2.0.0", "x", CancellationToken.None);

        await act.Should().NotThrowAsync();
        alerter.Recent(10).Should().ContainSingle();
    }

    [Fact]
    public async Task Keeps_Only_The_Most_Recent_Alerts()
    {
        var alerter = new UpdateAlerter(_paths, Http([]), "machine-1", () => null, () => Now);

        for (var i = 0; i < 230; i++)
            await alerter.RaiseAsync("rollback", $"2.0.{i}", "x", CancellationToken.None);

        File.ReadAllLines(_paths.AlertsFile).Length.Should().Be(200);
        alerter.Recent(1)[0].Version.Should().Be("2.0.229");
    }

    private sealed class CapturingHandler(List<(string Url, string Body)> sent, HttpStatusCode status, bool throws) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (throws)
                throw new HttpRequestException("connection refused");

            sent.Add((request.RequestUri!.ToString(), request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status);
        }
    }
}

public sealed class UpdaterStatusExtrasTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Notes_And_Alert_Are_Empty_When_There_Are_None()
    {
        var status = new UpdaterStatus("idle", "1.0.0", null, null, Now);

        UpdaterStatusText.Notes(status).Should().BeEmpty();
        UpdaterStatusText.Alert(status).Should().BeEmpty();
        UpdaterStatusText.Notes(null).Should().BeEmpty();
    }

    [Fact]
    public void Notes_And_Alert_Are_Shown_When_Present()
    {
        var status = new UpdaterStatus("waiting", "1.0.0", "2.0.0", null, Now, null, " Fixes receipts. ", "rollback 2.0.0");

        UpdaterStatusText.Notes(status).Should().Be("Fixes receipts.");
        UpdaterStatusText.Alert(status).Should().Be("rollback 2.0.0");
    }
}

public sealed class UpdaterFeedbackTextTests
{
    private static UpdaterStatus Status(string state, string? pending = null, string? result = null) =>
        new(state, "1.0.0", pending, result, DateTimeOffset.UtcNow);

    [Fact]
    public void Working_Text_Names_What_Is_Running()
    {
        UpdaterStatusText.Working("CHECK").Should().Contain("Checking");
        UpdaterStatusText.Working("UPDATE_NOW").Should().Contain("install");
    }

    [Fact]
    public void CheckFinished_Shows_The_Result_The_Updater_Reported()
    {
        UpdaterStatusText.CheckFinished(Status("idle", result: "Staged 5.2.0.")).Should().Be("Check finished: Staged 5.2.0.");
        UpdaterStatusText.CheckFinished(null).Should().Be("The check finished.");
    }

    [Fact]
    public void UpdateProgress_Is_Shown_Only_While_Something_Is_Queued_Or_Applying()
    {
        UpdaterStatusText.UpdateProgress(Status("applying", "5.2.0")).Should().Contain("Installing");
        UpdaterStatusText.UpdateProgress(Status("waiting", "5.2.0")).Should().Contain("5.2.0").And.Contain("idle");
        UpdaterStatusText.UpdateProgress(Status("idle")).Should().BeNull();
        UpdaterStatusText.UpdateProgress(null).Should().BeNull();
    }

    [Theory]
    [InlineData(0, "Updates resumed.")]
    [InlineData(60, "Updates paused for 1 hour.")]
    [InlineData(1440, "Updates paused for 24 hours.")]
    [InlineData(30, "Updates paused for 30 minutes.")]
    public void SnoozeConfirmed_Describes_The_Pause(int minutes, string expected) =>
        UpdaterStatusText.SnoozeConfirmed(minutes).Should().Be(expected);

    [Fact]
    public void The_Updater_Window_Loads_And_Exposes_Its_Buttons()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new FeeSyncer.Tray.UpdaterWindow();
                window.FindName("CheckButton").Should().NotBeNull();
                window.FindName("UpdateNowButton").Should().NotBeNull();
                window.FindName("BusyBar").Should().NotBeNull();
                window.FindName("MessageText").Should().NotBeNull();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        failure.Should().BeNull();
    }
}
