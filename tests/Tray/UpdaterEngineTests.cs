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

public sealed class UpdaterEngineTests : IDisposable
{
    private const string ManifestUrl = "https://s3.munywele.co.ke/fee-syncer/latest.json";
    private const string PayloadUrl = "https://s3.munywele.co.ke/fee-syncer/2.0.0/FeeSyncer-Payload-2.0.0.zip";

    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;
    private readonly UpdateStateStore _state;
    private readonly VersionLayout _layout;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string, byte[]> _files = [];
    private readonly UpdaterIdentity _identity = new("1.0.0", UpdateInstallerFlavor.SelfContained, null, "1.0.0", "machine-1");
    private byte[] _payload = [];

    public UpdaterEngineTests()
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

    private static byte[] MakeZip()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("service/a.txt").Open());
            writer.Write("payload");
        }

        return stream.ToArray();
    }

    private void Publish(
        long sequence = 100,
        string payloadUrl = PayloadUrl,
        bool requiresInstaller = false,
        string? sha256 = null,
        long? size = null)
    {
        _payload = MakeZip();
        var manifest = JsonSerializer.Serialize(new
        {
            schema = 2,
            sequence,
            issuedAt = Now.AddMinutes(-5),
            expiresAt = Now.AddDays(30),
            channels = new
            {
                stable = new
                {
                    version = "2.0.0",
                    publishedAt = Now.AddMinutes(-5),
                    requiresInstaller,
                    payload = new
                    {
                        url = payloadUrl,
                        sha256 = sha256 ?? Convert.ToHexString(SHA256.HashData(_payload)),
                        size = size ?? _payload.Length,
                    },
                },
            },
        });
        var bytes = Encoding.UTF8.GetBytes(manifest);
        _files[ManifestUrl] = bytes;
        _files[ManifestUrl + ".sig"] = _key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        _files[payloadUrl] = _payload;
    }

    private UpdaterEngine Create(ManifestSignatureVerifier? verifier = null)
    {
        var http = new HttpClient(new StubHandler(url => _files.TryGetValue(url, out var bytes)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
            : new HttpResponseMessage(HttpStatusCode.NotFound)));
        verifier ??= new ManifestSignatureVerifier([_key.ExportSubjectPublicKeyInfo()]);
        return new UpdaterEngine(http, verifier, _state, _layout, _paths, () => Now, [ManifestUrl]);
    }

    [Fact]
    public async Task Stages_A_Verified_Payload_And_Records_Pending()
    {
        Publish();

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
        _layout.IsStaged("2.0.0").Should().BeTrue();
        File.ReadAllText(Path.Combine(_paths.VersionDir("2.0.0"), "service", "a.txt")).Should().Be("payload");
        _state.LoadPending()!.Version.Should().Be("2.0.0");
        _state.LoadPending()!.From.Should().Be("1.0.0");
        _state.LoadSequence().Should().Be(100);
        Directory.GetFiles(_paths.DownloadsDir).Should().BeEmpty("the downloaded zip is removed after staging");
    }

    [Fact]
    public async Task Picks_The_Payload_That_Matches_The_Installed_Flavor()
    {
        Publish();
        var frameworkUrl = "https://s3.munywele.co.ke/fee-syncer/2.0.0/FeeSyncer-Framework-Payload-2.0.0.zip";
        var frameworkZip = MakeZip();
        _files[frameworkUrl] = frameworkZip;
        var manifest = JsonSerializer.Serialize(new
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
                    payloads = new
                    {
                        selfContained = new { url = "https://s3.munywele.co.ke/fee-syncer/2.0.0/missing.zip", sha256 = new string('A', 64), size = 1 },
                        framework = new { url = frameworkUrl, sha256 = Convert.ToHexString(SHA256.HashData(frameworkZip)), size = frameworkZip.Length },
                    },
                },
            },
        });
        var bytes = Encoding.UTF8.GetBytes(manifest);
        _files[ManifestUrl] = bytes;
        _files[ManifestUrl + ".sig"] = _key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        var result = await Create().CheckAndStageAsync(
            new UpdaterSettings(), _identity with { Flavor = UpdateInstallerFlavor.Framework }, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Staged);
    }

    [Fact]
    public async Task Refuses_To_Run_Without_A_Pinned_Key()
    {
        Publish();

        var result = await Create(new ManifestSignatureVerifier([])).CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Skipped);
        _layout.IsStaged("2.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_A_Manifest_Signed_By_Another_Key()
    {
        Publish();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var verifier = new ManifestSignatureVerifier([other.ExportSubjectPublicKeyInfo()]);

        var result = await Create(verifier).CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Failed);
        _layout.IsStaged("2.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_A_Payload_Whose_Hash_Differs_From_The_Signed_Value()
    {
        Publish(sha256: new string('A', 64));

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Failed);
        result.Message.Should().Contain("SHA-256");
        _layout.IsStaged("2.0.0").Should().BeFalse();
        _state.LoadPending().Should().BeNull();
    }

    [Fact]
    public async Task Rejects_A_Payload_Whose_Size_Differs_From_The_Signed_Value()
    {
        Publish(size: 5);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Failed);
        _layout.IsStaged("2.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_A_Payload_From_An_Untrusted_Host()
    {
        Publish(payloadUrl: "https://evil.example.com/2.0.0/payload.zip");

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Failed);
        result.Message.Should().Contain("trusted");
    }

    [Fact]
    public async Task Skips_Releases_That_Need_The_Full_Installer()
    {
        Publish(requiresInstaller: true);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Skipped);
        _layout.IsStaged("2.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task Skips_Quarantined_Versions()
    {
        Publish();
        _state.Quarantine("2.0.0");

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Skipped);
    }

    [Fact]
    public async Task Drops_A_Staged_Update_When_The_Manifest_Blocks_That_Version()
    {
        Publish();
        await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);
        _state.LoadPending().Should().NotBeNull();

        var manifest = JsonSerializer.Serialize(new
        {
            schema = 2,
            sequence = 200,
            issuedAt = Now.AddMinutes(-1),
            expiresAt = Now.AddDays(30),
            channels = new { stable = new { version = "2.0.0", publishedAt = Now, blockedVersions = new[] { "2.0.0" } } },
        });
        var bytes = Encoding.UTF8.GetBytes(manifest);
        _files[ManifestUrl] = bytes;
        _files[ManifestUrl + ".sig"] = _key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        _state.LoadPending().Should().BeNull();
    }

    [Fact]
    public async Task Does_Not_Stage_Twice()
    {
        Publish();
        await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.AlreadyPending);
    }

    [Fact]
    public async Task Rejects_A_Replayed_Older_Manifest()
    {
        _state.SaveSequence(500);
        Publish(sequence: 100);

        var result = await Create().CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.Failed);
        _layout.IsStaged("2.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task Reports_Up_To_Date_When_Already_On_The_Release()
    {
        Publish();

        var result = await Create().CheckAndStageAsync(
            new UpdaterSettings(), _identity with { InstalledVersion = "2.0.0" }, CancellationToken.None);

        result.Outcome.Should().Be(StageOutcome.UpToDate);
    }

    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.AbsoluteUri));
    }
}
