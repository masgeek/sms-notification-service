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

public sealed class TrayComponentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => TestDirs.Delete(_root);

    private string App => Path.Combine(_root, "app");

    private void Touch(string relative, string text = "x")
    {
        var path = Path.Combine(App, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static Version? Fake(string exePath) => new Version(1, 0, 0, 0); // four-part, as FileVersionInfo returns

    private static string MakeTrayZip(string root, params (string Name, string Text)[] entries)
    {
        var path = Path.Combine(root, $"{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }

        return path;
    }

    [Fact]
    public void Normalize_Makes_Four_Part_File_Versions_Equal_To_Three_Part_Folder_Names()
    {
        TrayComponent.Normalize(new Version(5, 1, 0, 0)).Should().Be(TrayComponent.Normalize(new Version(5, 1, 0)));
        TrayComponent.Normalize(new Version(5, 1, 0, 7)).Should().Be(new Version(5, 1, 0));
    }

    [Fact]
    public void Discover_Finds_The_Bundled_Build_And_Staged_Releases_And_Ignores_Staging_Folders()
    {
        Touch(@"versions\1.0.0\Tray\FeeSyncer.Tray.exe");
        new WindowsJunction().Create(Path.Combine(App, "current"), Path.Combine(App, "versions", "1.0.0"));
        Touch(@"tray-releases\5.2.0\FeeSyncer.Tray.exe");
        Touch(@"tray-releases\5.3.0.staging\FeeSyncer.Tray.exe");
        Touch(@"tray-releases\6.0.0\other.txt");
        Touch(@"tray-releases\notaversion\FeeSyncer.Tray.exe");

        var found = TrayComponent.Discover(App, Fake);

        found.Select(c => (c.Version.ToString(), c.Bundled)).Should().BeEquivalentTo([("1.0.0", true), ("5.2.0", false)]);
    }

    [Fact]
    public void Plan_Prefers_The_Newest_Build_Skips_Bad_Ones_And_Keeps_Bundled_As_Last_Resort()
    {
        var bundled = new TrayCandidate(new Version(5, 1, 0), "b", Bundled: true);
        var newest = new TrayCandidate(new Version(5, 3, 0), "n", Bundled: false);
        var middle = new TrayCandidate(new Version(5, 2, 0), "m", Bundled: false);
        var bad = new HashSet<string>(["5.3.0"], StringComparer.OrdinalIgnoreCase);

        TrayComponent.Plan([bundled, newest, middle], new HashSet<string>()).Select(c => c.Version.ToString())
            .Should().Equal("5.3.0", "5.2.0", "5.1.0");
        TrayComponent.Plan([bundled, newest, middle], bad).Select(c => c.Version.ToString())
            .Should().Equal("5.2.0", "5.1.0");

        // Even a bad bundled build stays in the plan: there must always be something to try.
        TrayComponent.Plan([bundled], new HashSet<string>(["5.1.0"])).Should().ContainSingle().Which.Bundled.Should().BeTrue();
    }

    [Fact]
    public void Stage_Unpacks_To_A_Release_Folder_And_Leaves_No_Staging_Folder()
    {
        var zip = MakeTrayZip(_root, ("FeeSyncer.Tray.exe", "exe"), ("sub/data.dll", "dll"));

        TrayComponent.Stage(App, "5.2.0", zip);

        File.ReadAllText(Path.Combine(App, @"tray-releases\5.2.0\FeeSyncer.Tray.exe")).Should().Be("exe");
        File.Exists(Path.Combine(App, @"tray-releases\5.2.0\sub\data.dll")).Should().BeTrue();
        Directory.Exists(Path.Combine(App, @"tray-releases\5.2.0.staging")).Should().BeFalse();
    }

    [Fact]
    public void Stage_Rejects_A_Payload_Without_The_Tray_Executable_And_Cleans_Up()
    {
        var zip = MakeTrayZip(_root, ("readme.txt", "no exe"));

        var act = () => TrayComponent.Stage(App, "5.2.0", zip);

        act.Should().Throw<InvalidDataException>();
        Directory.EnumerateDirectories(Path.Combine(App, "tray-releases")).Should().BeEmpty();
    }

    [Fact]
    public void Stage_Rejects_Entries_That_Escape_The_Release_Folder()
    {
        var zip = MakeTrayZip(_root, ("../evil.txt", "x"), ("FeeSyncer.Tray.exe", "exe"));

        var act = () => TrayComponent.Stage(App, "5.2.0", zip);

        act.Should().Throw<InvalidDataException>();
        File.Exists(Path.Combine(App, @"tray-releases\evil.txt")).Should().BeFalse();
        Directory.Exists(Path.Combine(App, @"tray-releases\5.2.0")).Should().BeFalse();
    }

    [Fact]
    public void Stage_Rejects_Unsafe_Version_Strings()
    {
        var zip = MakeTrayZip(_root, ("FeeSyncer.Tray.exe", "exe"));

        var act = () => TrayComponent.Stage(App, "..\\..\\x", zip);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Prune_Keeps_The_Newest_Two_Releases()
    {
        foreach (var version in new[] { "5.0.0", "5.1.0", "5.2.0", "5.10.0" })
            Touch($@"tray-releases\{version}\FeeSyncer.Tray.exe");

        TrayComponent.Prune(App);

        Directory.EnumerateDirectories(Path.Combine(App, "tray-releases")).Select(Path.GetFileName)
            .Should().BeEquivalentTo(["5.10.0", "5.2.0"], "5.10.0 sorts after 5.2.0 as a version, not as text");
    }

    [Fact]
    public void FindAppRoot_Walks_Up_From_A_Tray_Or_Release_Folder()
    {
        Touch(@"launcher\FeeSyncer.TrayLauncher.exe");
        Touch(@"tray-releases\5.2.0\FeeSyncer.Tray.exe");

        TrayComponent.FindAppRoot(Path.Combine(App, @"tray-releases\5.2.0")).Should().Be(App);
        TrayComponent.FindAppRoot(Path.Combine(_root, "elsewhere")).Should().BeNull();
    }

    [Fact]
    public void BadList_Round_Trips_And_Survives_A_Missing_File()
    {
        var list = new TrayBadList(Path.Combine(_root, "local", "tray-bad.txt"));
        list.Load().Should().BeEmpty();

        list.Add("5.2.0");
        list.Add("5.2.0");
        list.Add("5.3.0");

        new TrayBadList(Path.Combine(_root, "local", "tray-bad.txt")).Load().Should().BeEquivalentTo(["5.2.0", "5.3.0"]);
    }

    private sealed class FakeProcess(bool survives, int exitCode) : ITrayProcess
    {
        public bool WaitForExit(TimeSpan timeout) => !survives;

        public int ExitCode => exitCode;
    }

    private static TrayCandidate Candidate(string version, bool bundled = false) => new(new Version(version), version, bundled);

    [Fact]
    public void Supervisor_Falls_Back_To_The_Next_Build_And_Marks_The_Failed_One_Bad()
    {
        var bad = new List<string>();
        var started = new List<string>();
        var supervisor = new TrayLaunchSupervisor(
            c =>
            {
                started.Add(c.Version.ToString());
                return c.Version.Major == 6 ? new FakeProcess(survives: false, exitCode: 1) : new FakeProcess(survives: true, exitCode: 0);
            },
            bad.Add,
            _ => { });

        var outcome = supervisor.Run([Candidate("6.0.0"), Candidate("5.1.0", bundled: true)], TimeSpan.FromSeconds(1));

        outcome.Should().Be(TrayLaunchOutcome.Started);
        started.Should().Equal("6.0.0", "5.1.0");
        bad.Should().Equal("6.0.0");
    }

    [Fact]
    public void Supervisor_Treats_A_Clean_Exit_As_The_User_Quitting()
    {
        var bad = new List<string>();
        var supervisor = new TrayLaunchSupervisor(_ => new FakeProcess(survives: false, exitCode: 0), bad.Add, _ => { });

        supervisor.Run([Candidate("6.0.0"), Candidate("5.1.0", bundled: true)], TimeSpan.FromSeconds(1))
            .Should().Be(TrayLaunchOutcome.ExitedNormally);
        bad.Should().BeEmpty();
    }

    [Fact]
    public void Supervisor_Never_Blacklists_The_Bundled_Build_And_Reports_When_Everything_Failed()
    {
        var bad = new List<string>();
        var supervisor = new TrayLaunchSupervisor(
            c => c.Version.Major == 6 ? throw new IOException("locked") : new FakeProcess(survives: false, exitCode: 9),
            bad.Add,
            _ => { });

        supervisor.Run([Candidate("6.0.0"), Candidate("5.1.0", bundled: true)], TimeSpan.FromSeconds(1))
            .Should().Be(TrayLaunchOutcome.AllFailed);
        bad.Should().Equal("6.0.0");
    }
}

public sealed class TrayPayloadEngineTests : IDisposable
{
    private const string ManifestUrl = "https://s3.munywele.co.ke/fee-syncer/latest.json";
    private const string ServicePayloadUrl = "https://s3.munywele.co.ke/fee-syncer/2.0.0/FeeSyncer-Payload-2.0.0.zip";
    private const string TrayPayloadUrl = "https://s3.munywele.co.ke/fee-syncer/2.0.0/FeeSyncer-Tray-Payload-2.0.0.zip";

    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string, byte[]> _files = [];
    private readonly UpdaterIdentity _identity = new("1.0.0", UpdateInstallerFlavor.SelfContained, null, "1.0.0", "machine-1");

    public TrayPayloadEngineTests()
    {
        _paths = new UpdaterPaths(Path.Combine(_root, "app"), Path.Combine(_root, "state"));
    }

    public void Dispose()
    {
        _key.Dispose();
        TestDirs.Delete(_root);
    }

    private static byte[] Zip(string name, string text)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }

        return stream.ToArray();
    }

    private void InstallBundledTrayAndLauncher(bool launcher = true)
    {
        // The services' real layout: versions\1.0.0 plus a "current" junction, so the bundled Tray is reached through the link.
        var version = Path.Combine(_paths.AppRoot, "versions", "1.0.0");
        Directory.CreateDirectory(Path.Combine(version, "Tray"));
        File.WriteAllText(Path.Combine(version, "Tray", TrayComponent.ExeName), "old tray");
        new WindowsJunction().Create(_paths.CurrentLink, version);
        if (launcher)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TrayComponent.LauncherPath(_paths.AppRoot))!);
            File.WriteAllText(TrayComponent.LauncherPath(_paths.AppRoot), "launcher");
        }
    }

    private void Publish(string? traySha256 = null, bool includeTray = true)
    {
        var service = Zip("service/a.txt", "payload");
        var tray = Zip(TrayComponent.ExeName, "new tray");
        var channel = new Dictionary<string, object?>
        {
            ["version"] = "2.0.0",
            ["publishedAt"] = Now.AddMinutes(-5),
            ["payload"] = new { url = ServicePayloadUrl, sha256 = Convert.ToHexString(SHA256.HashData(service)), size = service.Length },
        };
        if (includeTray)
        {
            channel["trayPayloads"] = new
            {
                selfContained = new { url = TrayPayloadUrl, sha256 = traySha256 ?? Convert.ToHexString(SHA256.HashData(tray)), size = tray.Length, version = "2.0.0" },
            };
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schema = 2,
            sequence = 100,
            issuedAt = Now.AddMinutes(-5),
            expiresAt = Now.AddDays(30),
            channels = new { stable = channel },
        }));
        _files[ManifestUrl] = bytes;
        _files[ManifestUrl + ".sig"] = _key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        _files[ServicePayloadUrl] = service;
        _files[TrayPayloadUrl] = tray;
    }

    private async Task<StageResult> RunAsync(Version? installedTray = null)
    {
        var http = new HttpClient(new StubHandler(url => _files.TryGetValue(url, out var bytes)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
            : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var engine = new UpdaterEngine(
            http,
            new ManifestSignatureVerifier([_key.ExportSubjectPublicKeyInfo()]),
            new UpdateStateStore(_paths),
            new VersionLayout(_paths, new WindowsJunction()),
            _paths,
            () => Now,
            [ManifestUrl],
            _ => installedTray ?? new Version(1, 0, 0));
        return await engine.CheckAndStageAsync(new UpdaterSettings(), _identity, CancellationToken.None);
    }

    private string ReleaseDir => TrayComponent.ReleaseDir(_paths.AppRoot, "2.0.0");

    [Fact]
    public async Task Stages_A_Newer_Tray_Release_Next_To_The_Services_Without_Touching_Them()
    {
        InstallBundledTrayAndLauncher();
        Publish();

        await RunAsync();

        File.ReadAllText(Path.Combine(ReleaseDir, TrayComponent.ExeName)).Should().Be("new tray");
        Directory.GetFiles(_paths.DownloadsDir).Should().BeEmpty("the downloaded zip is removed");
        File.ReadAllText(Path.Combine(_paths.AppRoot, "current", "Tray", TrayComponent.ExeName)).Should().Be("old tray", "the running Tray's files are never modified");
    }

    [Fact]
    public async Task Does_Not_Download_A_Tray_Build_When_The_Launcher_Is_Not_Installed()
    {
        InstallBundledTrayAndLauncher(launcher: false);
        Publish();

        await RunAsync();

        Directory.Exists(ReleaseDir).Should().BeFalse("nothing would ever start a staged Tray without the launcher");
    }

    [Fact]
    public async Task Skips_The_Tray_Payload_When_The_Installed_Tray_Is_Already_That_New()
    {
        InstallBundledTrayAndLauncher();
        Publish();

        await RunAsync(installedTray: new Version(2, 0, 0, 0));

        Directory.Exists(ReleaseDir).Should().BeFalse();
    }

    [Fact]
    public async Task A_Corrupt_Tray_Payload_Is_Rejected_But_The_Service_Update_Still_Stages()
    {
        InstallBundledTrayAndLauncher();
        Publish(traySha256: new string('0', 64));

        var result = await RunAsync();

        Directory.Exists(ReleaseDir).Should().BeFalse();
        result.Outcome.Should().Be(StageOutcome.Staged);
    }

    [Fact]
    public async Task A_Release_Without_Tray_Payloads_Is_Handled()
    {
        InstallBundledTrayAndLauncher();
        Publish(includeTray: false);

        var result = await RunAsync();

        result.Outcome.Should().Be(StageOutcome.Staged);
        Directory.Exists(TrayComponent.ReleasesDir(_paths.AppRoot)).Should().BeFalse();
    }

    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.AbsoluteUri));
    }
}
