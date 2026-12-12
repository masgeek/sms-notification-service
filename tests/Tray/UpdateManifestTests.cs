using System.IO;
using System.Security.Cryptography;
using System.Text;
using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public sealed class ManifestSignatureVerifierTests
{
    private static readonly byte[] Manifest = Encoding.UTF8.GetBytes("{\"schema\":2,\"sequence\":1}");

    private static (byte[] PublicKey, ECDsa Key) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportSubjectPublicKeyInfo(), key);
    }

    private static byte[] Sign(ECDsa key, byte[] data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    [Fact]
    public void Verify_ValidSignature_ReturnsTrue()
    {
        var (publicKey, key) = NewKey();
        using var _ = key;

        new ManifestSignatureVerifier([publicKey]).Verify(Manifest, Sign(key, Manifest)).Should().BeTrue();
    }

    [Fact]
    public void Verify_TamperedManifest_ReturnsFalse()
    {
        var (publicKey, key) = NewKey();
        using var _ = key;
        var signature = Sign(key, Manifest);
        var tampered = (byte[])Manifest.Clone();
        tampered[^2] ^= 0x01;

        new ManifestSignatureVerifier([publicKey]).Verify(tampered, signature).Should().BeFalse();
    }

    [Fact]
    public void Verify_SignedByUnpinnedKey_ReturnsFalse()
    {
        var (pinned, pinnedKey) = NewKey();
        var (_, otherKey) = NewKey();
        using var _1 = pinnedKey;
        using var _2 = otherKey;

        new ManifestSignatureVerifier([pinned]).Verify(Manifest, Sign(otherKey, Manifest)).Should().BeFalse();
    }

    [Fact]
    public void Verify_SecondPinnedKey_AcceptsRotatedKey()
    {
        var (current, currentKey) = NewKey();
        var (next, nextKey) = NewKey();
        using var _1 = currentKey;
        using var _2 = nextKey;

        new ManifestSignatureVerifier([current, next]).Verify(Manifest, Sign(nextKey, Manifest)).Should().BeTrue();
    }

    [Fact]
    public void Verify_NoPinnedKeys_FailsClosed()
    {
        var (_, key) = NewKey();
        using var _ = key;

        new ManifestSignatureVerifier([]).Verify(Manifest, Sign(key, Manifest)).Should().BeFalse();
        ManifestSignatureVerifier.Production.KeyCount.Should().Be(0);
        ManifestSignatureVerifier.Production.Verify(Manifest, Sign(key, Manifest)).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void Verify_MalformedSignatureOrKey_ReturnsFalseWithoutThrowing(int length)
    {
        var (publicKey, key) = NewKey();
        using var _ = key;
        var verifier = new ManifestSignatureVerifier([publicKey, [1, 2, 3]]);

        verifier.Verify(Manifest, new byte[length]).Should().BeFalse();
    }
}

public sealed class SignedUpdateManifestTests
{
    [Fact]
    public void Parse_Schema1Manifest_ResolvesStableFromRootFields()
    {
        var json = """
            {"version":"1.2.3","publishedAt":"2026-01-01T00:00:00Z",
             "installers":{"selfContained":{"url":"https://s3.munywele.co.ke/fee-syncer/1.2.3/a.exe","sha256":"00","size":5}}}
            """;

        var manifest = SignedUpdateManifestParser.Parse(Encoding.UTF8.GetBytes(json));
        var release = manifest.ResolveChannel("stable");

        manifest.Schema.Should().Be(1);
        release!.Version.Should().Be("1.2.3");
        release.Installers!.SelfContained!.Size.Should().Be(5);
        release.RolloutPercent.Should().Be(100);
    }

    [Fact]
    public void Parse_Schema2WithChannels_ResolvesBetaCaseInsensitive()
    {
        var json = """
            {"schema":2,"sequence":7,"issuedAt":"2026-01-01T00:00:00Z","expiresAt":"2026-04-01T00:00:00Z",
             "version":"1.0.0",
             "channels":{"stable":{"version":"1.0.0"},"beta":{"version":"1.1.0-beta","rolloutPercent":10,"urgent":true}}}
            """;

        var manifest = SignedUpdateManifestParser.Parse(Encoding.UTF8.GetBytes(json));

        manifest.Sequence.Should().Be(7);
        manifest.ResolveChannel("BETA")!.RolloutPercent.Should().Be(10);
        manifest.ResolveChannel("beta")!.Urgent.Should().BeTrue();
        manifest.ResolveChannel("canary").Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    public void Parse_InvalidJson_ThrowsInvalidData(string json)
    {
        var act = () => SignedUpdateManifestParser.Parse(Encoding.UTF8.GetBytes(json));

        act.Should().Throw<InvalidDataException>();
    }
}

public sealed class UpdatePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static SignedUpdateManifest Manifest(Action<ChannelRelease>? configure = null, Action<SignedUpdateManifest>? root = null)
    {
        var release = new ChannelRelease { Version = "2.0.0" };
        configure?.Invoke(release);
        var manifest = new SignedUpdateManifest
        {
            Schema = 2,
            Sequence = 10,
            IssuedAt = Now.AddDays(-1),
            ExpiresAt = Now.AddDays(30),
            Channels = new() { ["stable"] = release },
        };
        root?.Invoke(manifest);
        return manifest;
    }

    private static UpdateContext Context(
        string installed = "1.0.0",
        long lastSeen = 5,
        UpdateInstallerFlavor flavor = UpdateInstallerFlavor.SelfContained,
        int? runtime = 10,
        string updater = "1.0.0") =>
        new(installed, lastSeen, flavor, runtime, updater, "machine-1", Now);

    private static UpdateDecision Evaluate(SignedUpdateManifest manifest, UpdateContext? context = null, UpdatePolicySettings? settings = null) =>
        UpdatePolicy.Evaluate(manifest, context ?? Context(), settings ?? new UpdatePolicySettings());

    [Fact]
    public void Evaluate_NewerVersion_IsAvailable()
    {
        var decision = Evaluate(Manifest());

        decision.Outcome.Should().Be(UpdateOutcome.UpdateAvailable);
        decision.Release!.Version.Should().Be("2.0.0");
    }

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("3.0.0")]
    public void Evaluate_EqualOrOlderTarget_IsUpToDate_NeverDowngrades(string installed) =>
        Evaluate(Manifest(), Context(installed)).Outcome.Should().Be(UpdateOutcome.UpToDate);

    [Fact]
    public void Evaluate_ExpiredManifest_IsRejected() =>
        Evaluate(Manifest(root: m => m.ExpiresAt = Now.AddSeconds(-1))).Outcome.Should().Be(UpdateOutcome.Rejected);

    [Fact]
    public void Evaluate_ManifestIssuedFarInFuture_IsRejected() =>
        Evaluate(Manifest(root: m => m.IssuedAt = Now.AddHours(1))).Outcome.Should().Be(UpdateOutcome.Rejected);

    [Fact]
    public void Evaluate_MissingTimes_IsRejected() =>
        Evaluate(Manifest(root: m => m.ExpiresAt = null)).Outcome.Should().Be(UpdateOutcome.Rejected);

    [Fact]
    public void Evaluate_LowerSequenceThanSeen_IsRejected_EqualIsAllowed()
    {
        Evaluate(Manifest(), Context(lastSeen: 11)).Outcome.Should().Be(UpdateOutcome.Rejected);
        Evaluate(Manifest(), Context(lastSeen: 10)).Outcome.Should().Be(UpdateOutcome.UpdateAvailable);
    }

    [Fact]
    public void Evaluate_NewerSchema_IsRejected() =>
        Evaluate(Manifest(root: m => m.Schema = 99)).Outcome.Should().Be(UpdateOutcome.Rejected);

    [Fact]
    public void Evaluate_Paused_IsDeferred() =>
        Evaluate(Manifest(r => r.Paused = true)).Outcome.Should().Be(UpdateOutcome.Deferred);

    [Fact]
    public void Evaluate_BlockedVersion_IsRejected() =>
        Evaluate(Manifest(r => r.BlockedVersions = ["2.0.0"])).Outcome.Should().Be(UpdateOutcome.Rejected);

    [Fact]
    public void Evaluate_PinnedToOtherVersion_IsDeferred_PinnedToTargetIsAvailable()
    {
        Evaluate(Manifest(), settings: new UpdatePolicySettings { PinnedVersion = "1.5.0" })
            .Outcome.Should().Be(UpdateOutcome.Deferred);
        Evaluate(Manifest(), settings: new UpdatePolicySettings { PinnedVersion = "2.0.0" })
            .Outcome.Should().Be(UpdateOutcome.UpdateAvailable);
    }

    [Fact]
    public void Evaluate_AboveMaxVersion_IsDeferred() =>
        Evaluate(Manifest(), settings: new UpdatePolicySettings { MaxVersion = "1.9.9" })
            .Outcome.Should().Be(UpdateOutcome.Deferred);

    [Fact]
    public void Evaluate_BelowMinFromVersion_IsRejected() =>
        Evaluate(Manifest(r => r.MinFromVersion = "1.5.0")).Outcome.Should().Be(UpdateOutcome.Rejected);

    [Fact]
    public void Evaluate_UpdaterTooOld_IsDeferred() =>
        Evaluate(Manifest(r => r.MinUpdaterVersion = "1.1.0")).Outcome.Should().Be(UpdateOutcome.Deferred);

    [Fact]
    public void Evaluate_FrameworkFlavorWithoutRequiredRuntime_IsDeferred_SelfContainedIgnoresIt()
    {
        var manifest = Manifest(r => r.RequiresRuntime = 11);

        Evaluate(manifest, Context(flavor: UpdateInstallerFlavor.Framework, runtime: 10))
            .Outcome.Should().Be(UpdateOutcome.Deferred);
        Evaluate(manifest, Context(flavor: UpdateInstallerFlavor.SelfContained, runtime: null))
            .Outcome.Should().Be(UpdateOutcome.UpdateAvailable);
    }

    [Fact]
    public void Evaluate_UnknownChannel_IsUpToDate() =>
        Evaluate(Manifest(), settings: new UpdatePolicySettings { Channel = "beta" })
            .Outcome.Should().Be(UpdateOutcome.UpToDate);

    [Fact]
    public void Evaluate_RolloutZero_Defers_Hundred_Allows()
    {
        Evaluate(Manifest(r => r.RolloutPercent = 0)).Outcome.Should().Be(UpdateOutcome.Deferred);
        Evaluate(Manifest(r => r.RolloutPercent = 100)).Outcome.Should().Be(UpdateOutcome.UpdateAvailable);
    }

    [Fact]
    public void RolloutBucket_IsDeterministicInRange_AndRaisingPercentOnlyAddsMachines()
    {
        var buckets = Enumerable.Range(0, 2000).Select(i => UpdatePolicy.RolloutBucket($"machine-{i}", "2.0.0")).ToArray();

        buckets.Should().OnlyContain(b => b >= 0 && b < 100);
        UpdatePolicy.RolloutBucket("machine-1", "2.0.0").Should().Be(UpdatePolicy.RolloutBucket("machine-1", "2.0.0"));
        buckets.Count(b => b < 10).Should().BeInRange(120, 280);
        buckets.Distinct().Count().Should().BeGreaterThan(90);
    }
}

public sealed class MaintenanceWindowTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static DateTimeOffset At(int hour, int minute = 0) => new(2026, 6, 1, hour, minute, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("01:00-05:00", true)]
    [InlineData("22:00-04:00", true)]
    [InlineData("1:00-5:00", false)]
    [InlineData("01:00", false)]
    [InlineData("05:00-05:00", false)]
    [InlineData("", false)]
    [InlineData("aa:bb-cc:dd", false)]
    public void TryParse_ValidatesFormat(string text, bool expected) =>
        MaintenanceWindow.TryParse(text, out _).Should().Be(expected);

    [Theory]
    [InlineData(0, 59, false)]
    [InlineData(1, 0, true)]
    [InlineData(4, 59, true)]
    [InlineData(5, 0, false)]
    public void IsOpen_SameDayWindow(int hour, int minute, bool expected)
    {
        MaintenanceWindow.TryParse("01:00-05:00", out var window);

        window.IsOpen(At(hour, minute), Utc).Should().Be(expected);
    }

    [Theory]
    [InlineData(21, 59, false)]
    [InlineData(22, 0, true)]
    [InlineData(23, 59, true)]
    [InlineData(0, 0, true)]
    [InlineData(3, 59, true)]
    [InlineData(4, 0, false)]
    public void IsOpen_CrossesMidnight(int hour, int minute, bool expected)
    {
        MaintenanceWindow.TryParse("22:00-04:00", out var window);

        window.IsOpen(At(hour, minute), Utc).Should().Be(expected);
    }

    [Fact]
    public void IsOpen_UsesLocalWallClockOfTheGivenTimeZone()
    {
        MaintenanceWindow.TryParse("01:00-05:00", out var window);
        var nairobi = TimeZoneInfo.CreateCustomTimeZone("EAT", TimeSpan.FromHours(3), "EAT", "EAT");

        window.IsOpen(At(22), nairobi).Should().BeTrue();   // 01:00 local
        window.IsOpen(At(3), nairobi).Should().BeFalse();   // 06:00 local
    }

    [Fact]
    public void UntilOpen_IsZeroWhenOpen_AndWrapsToNextDay()
    {
        MaintenanceWindow.TryParse("01:00-05:00", out var window);

        window.UntilOpen(At(2), Utc).Should().Be(TimeSpan.Zero);
        window.UntilOpen(At(0, 30), Utc).Should().Be(TimeSpan.FromMinutes(30));
        window.UntilOpen(At(6), Utc).Should().Be(TimeSpan.FromHours(19));
    }
}
