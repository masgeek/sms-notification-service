using System.IO;
using System.IO.Compression;
using System.ServiceProcess;
using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public sealed class ApplySchedulerTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Noon = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset TwoAm = new(2026, 6, 10, 2, 0, 0, TimeSpan.Zero);

    private static PendingUpdate Pending(DateTimeOffset stagedAt, bool urgent = false) => new("2.0.0", "1.0.0", stagedAt, urgent);

    [Fact]
    public void NoPending_IsIdle() =>
        ApplyScheduler.Decide(new UpdaterSettings(), null, Noon, Utc, busy: false).Action.Should().Be(ApplyAction.None);

    [Fact]
    public void Immediate_AppliesAtOnceWhenIdle_EvenOutsideWindow() =>
        ApplyScheduler.Decide(new UpdaterSettings(), Pending(Noon), Noon, Utc, busy: false).Action.Should().Be(ApplyAction.ApplyNow);

    [Fact]
    public void Immediate_WaitsWhileBusy()
    {
        var decision = ApplyScheduler.Decide(new UpdaterSettings(), Pending(Noon), Noon.AddMinutes(5), Utc, busy: true);

        decision.Action.Should().Be(ApplyAction.Wait);
        decision.RetryIn.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void Immediate_FallsBackToAtRestartAfterMaxWait()
    {
        var decision = ApplyScheduler.Decide(new UpdaterSettings(), Pending(Noon), Noon.AddMinutes(31), Utc, busy: true);

        decision.Action.Should().Be(ApplyAction.None);
    }

    [Fact]
    public void Immediate_UrgentGetsTwiceTheWait()
    {
        var decision = ApplyScheduler.Decide(new UpdaterSettings(), Pending(Noon, urgent: true), Noon.AddMinutes(45), Utc, busy: true);

        decision.Action.Should().Be(ApplyAction.Wait);
    }

    [Fact]
    public void InWindow_WaitsForTheWindow()
    {
        var settings = new UpdaterSettings { ApplyMode = ApplyMode.InWindow };

        var decision = ApplyScheduler.Decide(settings, Pending(Noon), Noon, Utc, busy: false);

        decision.Action.Should().Be(ApplyAction.Wait);
        decision.RetryIn.Should().Be(TimeSpan.FromHours(13));
    }

    [Fact]
    public void InWindow_AppliesInsideTheWindowWhenIdle()
    {
        var settings = new UpdaterSettings { ApplyMode = ApplyMode.InWindow };

        ApplyScheduler.Decide(settings, Pending(Noon.AddHours(-1)), TwoAm, Utc, busy: false).Action.Should().Be(ApplyAction.ApplyNow);
        ApplyScheduler.Decide(settings, Pending(Noon.AddHours(-1)), TwoAm, Utc, busy: true).Action.Should().Be(ApplyAction.Wait);
    }

    [Fact]
    public void AtRestart_WaitsUntilOverdueThenUsesTheWindow()
    {
        var settings = new UpdaterSettings { ApplyMode = ApplyMode.AtRestart };

        ApplyScheduler.Decide(settings, Pending(TwoAm.AddDays(-2)), TwoAm, Utc, busy: false).Action.Should().Be(ApplyAction.None);
        ApplyScheduler.Decide(settings, Pending(TwoAm.AddDays(-8)), TwoAm, Utc, busy: false).Action.Should().Be(ApplyAction.ApplyNow);
        ApplyScheduler.Decide(settings, Pending(TwoAm.AddDays(-8)), Noon, Utc, busy: false).Action.Should().Be(ApplyAction.Wait);
    }

    [Fact]
    public void AtRestart_UrgentIsOverdueImmediately()
    {
        var settings = new UpdaterSettings { ApplyMode = ApplyMode.AtRestart };

        ApplyScheduler.Decide(settings, Pending(TwoAm, urgent: true), TwoAm, Utc, busy: false).Action.Should().Be(ApplyAction.ApplyNow);
    }

    [Fact]
    public void Snooze_DefersEverythingExceptForceNow()
    {
        var snoozed = Noon.AddHours(1);

        ApplyScheduler.Decide(new UpdaterSettings(), Pending(Noon), Noon, Utc, busy: false, snoozed).Action.Should().Be(ApplyAction.Wait);
        ApplyScheduler.Decide(new UpdaterSettings(), Pending(Noon), Noon, Utc, busy: false, snoozed, forceNow: true).Action.Should().Be(ApplyAction.ApplyNow);
    }

    [Fact]
    public void ForceNow_OverridesApplyMode() =>
        ApplyScheduler.Decide(new UpdaterSettings { ApplyMode = ApplyMode.AtRestart }, Pending(Noon), Noon, Utc, busy: false, forceNow: true)
            .Action.Should().Be(ApplyAction.ApplyNow);
}

public sealed class UpdaterSettingsTests
{
    [Fact]
    public void Defaults_AreImmediateStable()
    {
        var settings = new UpdaterSettings();

        settings.ApplyMode.Should().Be(ApplyMode.Immediate);
        settings.Channel.Should().Be("stable");
        settings.Window.ToString().Should().Be("01:00-05:00");
    }

    [Fact]
    public void Load_ReadsModeAndFallsBackOnGarbage()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "updatersettings.json");
            File.WriteAllText(path, "{ \"applyMode\": \"InWindow\", \"maintenanceWindow\": \"22:00-04:00\" }");
            var loaded = UpdaterSettings.Load(path);
            loaded.ApplyMode.Should().Be(ApplyMode.InWindow);
            loaded.Window.ToString().Should().Be("22:00-04:00");

            File.WriteAllText(path, "not json");
            UpdaterSettings.Load(path).ApplyMode.Should().Be(ApplyMode.Immediate);
            UpdaterSettings.Load(Path.Combine(dir, "missing.json")).Enabled.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public sealed class VersionLayoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;
    private readonly VersionLayout _layout;

    public VersionLayoutTests()
    {
        _paths = new UpdaterPaths(Path.Combine(_root, "app"), Path.Combine(_root, "state"));
        _layout = new VersionLayout(_paths, new WindowsJunction());
    }

    public void Dispose() => TestDirs.Delete(_root);

    private string MakeZip(params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }

        return path;
    }

    [Fact]
    public void Stage_ExtractsPayloadWithoutTouchingCurrent()
    {
        _layout.Stage("1.0.0", MakeZip(("service/a.txt", "one")));
        _layout.Swap("1.0.0");

        _layout.Stage("2.0.0", MakeZip(("service/a.txt", "two")));

        _layout.CurrentVersion().Should().Be("1.0.0");
        File.ReadAllText(Path.Combine(_paths.CurrentLink, "service", "a.txt")).Should().Be("one");
        File.ReadAllText(Path.Combine(_paths.VersionDir("2.0.0"), "service", "a.txt")).Should().Be("two");
        Directory.Exists(_paths.StagingDir("2.0.0")).Should().BeFalse();
    }

    [Fact]
    public void Swap_FlipsTheJunctionBothWays()
    {
        _layout.Stage("1.0.0", MakeZip(("a.txt", "one")));
        _layout.Stage("2.0.0", MakeZip(("a.txt", "two")));

        _layout.Swap("1.0.0");
        _layout.Swap("2.0.0");
        File.ReadAllText(Path.Combine(_paths.CurrentLink, "a.txt")).Should().Be("two");

        _layout.Swap("1.0.0");
        File.ReadAllText(Path.Combine(_paths.CurrentLink, "a.txt")).Should().Be("one");
        _layout.CurrentVersion().Should().Be("1.0.0");
        File.Exists(Path.Combine(_paths.VersionDir("2.0.0"), "a.txt")).Should().BeTrue("removing the link must not delete the target");
    }

    [Fact]
    public void Swap_RejectsUnstagedVersion()
    {
        var act = () => _layout.Swap("9.9.9");

        act.Should().Throw<DirectoryNotFoundException>();
    }

    [Fact]
    public void Stage_RejectsZipSlipAndLeavesNothingBehind()
    {
        var zip = MakeZip(("../evil.txt", "x"));

        var act = () => _layout.Stage("2.0.0", zip);

        act.Should().Throw<InvalidDataException>();
        _layout.IsStaged("2.0.0").Should().BeFalse();
        Directory.Exists(_paths.StagingDir("2.0.0")).Should().BeFalse();
        File.Exists(Path.Combine(_paths.VersionsDir, "evil.txt")).Should().BeFalse();
    }

    [Theory]
    [InlineData("..")]
    [InlineData("1.0.0\\..\\x")]
    [InlineData("not-a-version")]
    public void Stage_RejectsUnsafeVersionNames(string version)
    {
        var act = () => _layout.Stage(version, MakeZip(("a.txt", "x")));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Prune_KeepsOnlyListedVersions()
    {
        foreach (var version in new[] { "1.0.0", "2.0.0", "3.0.0" })
            _layout.Stage(version, MakeZip(("a.txt", version)));

        _layout.Prune(["2.0.0", "3.0.0"]);

        _layout.IsStaged("1.0.0").Should().BeFalse();
        _layout.IsStaged("2.0.0").Should().BeTrue();
        _layout.IsStaged("3.0.0").Should().BeTrue();
    }
}

public sealed class ApplyOrchestratorTests : IDisposable
{
    private static readonly string[] Services = ["FeeSyncer.Sms", "FeeSyncer.Agent"];

    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdaterPaths _paths;
    private readonly VersionLayout _layout;
    private readonly UpdateStateStore _state;
    private readonly FakeServices _control = new();
    private readonly FakeProbe _probe;
    private DateTimeOffset _clock = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    public ApplyOrchestratorTests()
    {
        _paths = new UpdaterPaths(Path.Combine(_root, "app"), Path.Combine(_root, "state"));
        _layout = new VersionLayout(_paths, new WindowsJunction());
        _state = new UpdateStateStore(_paths);
        _probe = new FakeProbe(_layout, _control);

        Stage("1.0.0");
        Stage("2.0.0");
        _layout.Swap("1.0.0");
    }

    public void Dispose() => TestDirs.Delete(_root);

    private void Stage(string version)
    {
        var zip = Path.Combine(_root, version + ".zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("service/a.txt").Open());
            writer.Write(version);
        }

        _layout.Stage(version, zip);
    }

    private ApplyOrchestrator Create() => new(
        _layout,
        _state,
        new ServiceRestarter(_control, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)),
        _control,
        _probe,
        Services,
        () => _clock,
        (delay, _) =>
        {
            _clock += delay;
            _control.OnTick?.Invoke();
            return Task.CompletedTask;
        });

    private static PendingUpdate Pending() => new("2.0.0", "1.0.0", DateTimeOffset.UtcNow, false);

    [Fact]
    public async Task Apply_SwapsRestartsAndKeepsPreviousVersion()
    {
        var pending = Pending();
        _state.SavePending(pending);

        var result = await Create().ApplyAsync(pending, TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Applied);
        _layout.CurrentVersion().Should().Be("2.0.0");
        _layout.IsStaged("1.0.0").Should().BeTrue("N-1 is kept for rollback");
        _state.LoadPending().Should().BeNull();
        _state.LoadApply().Should().BeNull();
        _state.HasRestartIntent.Should().BeFalse();
        _control.Log.Should().ContainInOrder("stop:FeeSyncer.Agent", "stop:FeeSyncer.Sms", "start:FeeSyncer.Sms", "start:FeeSyncer.Agent");
    }

    [Fact]
    public async Task Apply_DefersWhenAServiceIsBusyAndChangesNothing()
    {
        _probe.Busy.Add("FeeSyncer.Sms");

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Deferred);
        _layout.CurrentVersion().Should().Be("1.0.0");
        _control.Log.Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_TreatsARunningServiceThatDoesNotAnswerAsBusy()
    {
        _probe.Silent.Add("FeeSyncer.Agent");

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Deferred);
    }

    [Fact]
    public async Task Apply_SkipsServicesThatAreNotInstalled()
    {
        _control.NotInstalled.Add("FeeSyncer.Agent");

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Applied);
    }

    [Fact]
    public async Task Apply_RollsBackAndQuarantinesWhenAServiceDiesDuringHealthWatch()
    {
        var pending = Pending();
        _state.SavePending(pending);
        var ticks = 0;
        _control.OnTick = () =>
        {
            if (++ticks == 3 && _layout.CurrentVersion() == "2.0.0")
                _control.Statuses["FeeSyncer.Sms"] = ServiceControllerStatus.Stopped;
        };

        var result = await Create().ApplyAsync(pending, TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.RolledBack);
        _layout.CurrentVersion().Should().Be("1.0.0");
        _state.LoadQuarantine().Should().Contain("2.0.0");
        _state.LoadPending().Should().BeNull();
        _state.HasRestartIntent.Should().BeFalse();
        _control.Statuses["FeeSyncer.Sms"].Should().Be(ServiceControllerStatus.Running);
    }

    [Fact]
    public async Task Apply_RollsBackWhenAServiceReportsTheWrongVersion()
    {
        _probe.VersionOverride["FeeSyncer.Agent"] = "1.0.0";

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.RolledBack);
        _layout.CurrentVersion().Should().Be("1.0.0");
    }

    [Fact]
    public async Task Apply_RollsBackWhenAServiceFailsToStart()
    {
        _control.FailStartWhen = () => _layout.CurrentVersion() == "2.0.0";

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.RolledBack);
        _layout.CurrentVersion().Should().Be("1.0.0");
        _state.LoadQuarantine().Should().Contain("2.0.0");
    }

    [Fact]
    public async Task Apply_DefersAndRestartsServicesWhenStopTimesOut()
    {
        _control.FailStop.Add("FeeSyncer.Agent");

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.StopFailed);
        _layout.CurrentVersion().Should().Be("1.0.0");
        _state.HasRestartIntent.Should().BeFalse();
        _control.Log.Should().Contain("start:FeeSyncer.Sms");
    }

    [Fact]
    public async Task Apply_FailsCleanlyWhenStagedFilesAreMissing()
    {
        var pending = new PendingUpdate("3.0.0", "1.0.0", DateTimeOffset.UtcNow, false);
        _state.SavePending(pending);

        var result = await Create().ApplyAsync(pending, TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Failed);
        _state.LoadPending().Should().BeNull();
    }

    [Fact]
    public async Task Recover_RollsBackAfterTooManyAttempts()
    {
        _layout.Swap("2.0.0");
        _state.SaveApply(new ApplyRecord("1.0.0", "2.0.0", 3, _clock));

        var result = await Create().RecoverAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        result!.Outcome.Should().Be(ApplyOutcome.RolledBack);
        _layout.CurrentVersion().Should().Be("1.0.0");
    }

    [Fact]
    public async Task Recover_ConfirmsAHealthyInterruptedApply()
    {
        _layout.Swap("2.0.0");
        _state.SaveApply(new ApplyRecord("1.0.0", "2.0.0", 1, _clock));

        var result = await Create().RecoverAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        result!.Outcome.Should().Be(ApplyOutcome.Applied);
        _state.LoadApply().Should().BeNull();
    }

    [Fact]
    public async Task Recover_DoesNothingWithoutAnApplyRecord()
    {
        (await Create().RecoverAsync(TimeSpan.FromMinutes(5), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Apply_RefusesAVersionThatIsNotNewerThanTheInstalledOne()
    {
        _layout.Swap("2.0.0");
        var pending = Pending();
        _state.SavePending(pending);

        var result = await Create().ApplyAsync(pending, TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Failed);
        _state.LoadPending().Should().BeNull();
        _control.Log.Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_RefusesAQuarantinedVersion()
    {
        _state.Quarantine("2.0.0");
        var pending = Pending();
        _state.SavePending(pending);

        var result = await Create().ApplyAsync(pending, TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Failed);
        _state.LoadPending().Should().BeNull();
    }

    [Fact]
    public async Task Apply_LeavesAServiceThatWasStoppedByAnAdministratorStopped()
    {
        _control.Statuses["FeeSyncer.Agent"] = ServiceControllerStatus.Stopped;

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.Applied);
        _control.Log.Should().NotContain("start:FeeSyncer.Agent");
        _control.Statuses["FeeSyncer.Agent"].Should().Be(ServiceControllerStatus.Stopped);
    }

    [Fact]
    public async Task Apply_RollsBackWhenAServiceStopsAnsweringItsStatusPipeAfterTheSettleTime()
    {
        _probe.SilentOnVersion["FeeSyncer.Agent"] = "2.0.0";

        var result = await Create().ApplyAsync(Pending(), TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Outcome.Should().Be(ApplyOutcome.RolledBack);
        result.Message.Should().Contain("status pipe");
    }

    [Fact]
    public async Task Apply_NeverLeavesServicesStoppedWhenTheUpdaterIsCancelledMidApply()
    {
        using var cts = new CancellationTokenSource();
        var pending = Pending();
        _state.SavePending(pending);
        var ticks = 0;
        _control.OnTick = () =>
        {
            if (++ticks == 2)
                cts.Cancel();
        };
        var orchestrator = new ApplyOrchestrator(
            _layout,
            _state,
            new ServiceRestarter(_control, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)),
            _control,
            _probe,
            Services,
            () => _clock,
            (delay, token) =>
            {
                _clock += delay;
                _control.OnTick?.Invoke();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        var act = () => orchestrator.ApplyAsync(pending, TimeSpan.FromMinutes(5), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _control.Statuses.Values.Should().OnlyContain(status => status == ServiceControllerStatus.Running);
        _state.LoadApply().Should().NotBeNull("the next start finishes the health check");
    }

    [Fact]
    public async Task Recover_RestartsServicesAnInterruptedApplyLeftStopped()
    {
        _state.SaveApply(new ApplyRecord("1.0.0", "2.0.0", 1, _clock, [.. Services]));
        _state.MarkRestartIntent();
        _control.Statuses["FeeSyncer.Sms"] = ServiceControllerStatus.Stopped;
        _control.Statuses["FeeSyncer.Agent"] = ServiceControllerStatus.Stopped;

        var result = await Create().RecoverAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        result.Should().BeNull("the swap never happened, so there is nothing to confirm");
        _control.Statuses.Values.Should().OnlyContain(status => status == ServiceControllerStatus.Running);
        _layout.CurrentVersion().Should().Be("1.0.0");
        _state.LoadApply().Should().BeNull();
        _state.HasRestartIntent.Should().BeFalse();
    }

    [Fact]
    public async Task Recover_RepairsAMissingCurrentJunction()
    {
        Directory.Delete(_paths.CurrentLink, recursive: false);
        _state.SaveApply(new ApplyRecord("1.0.0", "2.0.0", 1, _clock, [.. Services]));

        await Create().RecoverAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        _layout.CurrentVersion().Should().Be("1.0.0");
    }

    [Fact]
    public async Task Recover_DoesNotRollBackAHealthyReleaseWhoseServicesAreStillStartingAfterReboot()
    {
        _layout.Swap("2.0.0");
        _state.SaveApply(new ApplyRecord("1.0.0", "2.0.0", 1, _clock, [.. Services]));
        _control.Statuses["FeeSyncer.Sms"] = ServiceControllerStatus.StartPending;
        _control.Statuses["FeeSyncer.Agent"] = ServiceControllerStatus.Stopped;
        var ticks = 0;
        _control.OnTick = () =>
        {
            if (++ticks == 4)
            {
                _control.Statuses["FeeSyncer.Sms"] = ServiceControllerStatus.Running;
                _control.Statuses["FeeSyncer.Agent"] = ServiceControllerStatus.Running;
            }
        };

        var result = await Create().RecoverAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        result!.Outcome.Should().Be(ApplyOutcome.Applied);
        _state.LoadQuarantine().Should().BeEmpty();
    }

    private sealed class FakeServices : IServiceControl
    {
        public Dictionary<string, ServiceControllerStatus> Statuses { get; } = new()
        {
            ["FeeSyncer.Sms"] = ServiceControllerStatus.Running,
            ["FeeSyncer.Agent"] = ServiceControllerStatus.Running,
        };

        public List<string> Log { get; } = [];
        public HashSet<string> NotInstalled { get; } = [];
        public HashSet<string> FailStop { get; } = [];
        public Func<bool>? FailStartWhen { get; set; }
        public Action? OnTick { get; set; }

        public ServiceControllerStatus? GetStatus(string serviceName) =>
            NotInstalled.Contains(serviceName) ? null : Statuses[serviceName];

        public Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Log.Add("stop:" + serviceName);
            if (FailStop.Contains(serviceName))
                return Task.FromResult(false);

            Statuses[serviceName] = ServiceControllerStatus.Stopped;
            return Task.FromResult(true);
        }

        public Task<bool> StartAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Log.Add("start:" + serviceName);
            if (FailStartWhen?.Invoke() == true)
                return Task.FromResult(false);

            Statuses[serviceName] = ServiceControllerStatus.Running;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeProbe(VersionLayout layout, FakeServices control) : IStatusProbe
    {
        public HashSet<string> Busy { get; } = [];
        public HashSet<string> Silent { get; } = [];
        public Dictionary<string, string> VersionOverride { get; } = [];

        /// <summary>Services that stop answering once the layout runs this version.</summary>
        public Dictionary<string, string> SilentOnVersion { get; } = [];

        public Task<BusyStatus?> QueryAsync(string serviceName, CancellationToken cancellationToken)
        {
            if (Silent.Contains(serviceName) || control.Statuses[serviceName] != ServiceControllerStatus.Running)
                return Task.FromResult<BusyStatus?>(null);

            if (SilentOnVersion.TryGetValue(serviceName, out var silentVersion) && layout.CurrentVersion() == silentVersion)
                return Task.FromResult<BusyStatus?>(null);

            var version = VersionOverride.GetValueOrDefault(serviceName) ?? layout.CurrentVersion() ?? "0.0.0";
            return Task.FromResult<BusyStatus?>(new BusyStatus(serviceName, version, Busy.Contains(serviceName), [], DateTimeOffset.UtcNow));
        }
    }
}

internal static class TestDirs
{
    /// <summary>Deletes a temp tree that may contain a <c>current</c> junction (recursive delete cannot cross it).</summary>
    public static void Delete(string root)
    {
        var link = Path.Combine(root, "app", "current");
        if (Directory.Exists(link))
            Directory.Delete(link, recursive: false);

        Directory.Delete(root, recursive: true);
    }
}

public sealed class StateDirectoryTests
{
    [Fact]
    public void Secure_CutsInheritanceAndLimitsAccessToSystemAdministratorsAndTheCaller()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(root, "Updates");
            var caller = System.Security.Principal.WindowsIdentity.GetCurrent().User!;

            StateDirectory.Secure(path, caller);

            var security = new DirectoryInfo(path).GetAccessControl();
            security.AreAccessRulesProtected.Should().BeTrue();
            var identities = security.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                .Select(rule => rule.IdentityReference.Value)
                .ToList();
            identities.Should().BeEquivalentTo([
                "S-1-5-18",
                "S-1-5-32-544",
                caller.Value,
            ]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
