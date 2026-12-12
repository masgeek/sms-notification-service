using System.IO;
using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public sealed class UpdaterControlTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
    private static string UniquePipe() => "FeeSyncer.Updater.Test." + Guid.NewGuid().ToString("N");

    private static UpdaterStatus Status() => new("idle", "1.0.0", null, "ok", Now);

    private static async Task<(UpdaterControlServer Server, UpdaterControlState State, string Pipe)> StartAsync(bool admin)
    {
        var state = new UpdaterControlState();
        var pipe = UniquePipe();
        var server = new UpdaterControlServer(pipe, state, Status, _ => admin, () => Now);
        server.Start();
        await Task.Yield();
        return (server, state, pipe);
    }

    [Fact]
    public async Task Status_IsAvailableToAnyone()
    {
        var (server, _, pipe) = await StartAsync(admin: false);
        await using var _ = server;

        var reply = await UpdaterControlClient.SendAsync("STATUS", TimeSpan.FromSeconds(5), pipe);

        reply!.Ok.Should().BeTrue();
        reply.Status!.InstalledVersion.Should().Be("1.0.0");
    }

    [Theory]
    [InlineData("UPDATE_NOW")]
    [InlineData("CHECK")]
    [InlineData("SNOOZE 60")]
    public async Task MutatingVerbs_AreDeniedWithoutAdministrator(string command)
    {
        var (server, state, pipe) = await StartAsync(admin: false);
        await using var _ = server;

        var reply = await UpdaterControlClient.SendAsync(command, TimeSpan.FromSeconds(5), pipe);

        reply!.Ok.Should().BeFalse();
        reply.Message.Should().Contain("Administrator");
        state.TakeUpdateNowRequest().Should().BeFalse();
        state.TakeCheckRequest().Should().BeFalse();
        state.SnoozedUntil.Should().BeNull();
    }

    [Fact]
    public async Task UpdateNowAndCheck_AreRecordedForAdministrators()
    {
        var (server, state, pipe) = await StartAsync(admin: true);
        await using var _ = server;

        (await UpdaterControlClient.SendAsync("UPDATE_NOW", TimeSpan.FromSeconds(5), pipe))!.Ok.Should().BeTrue();
        (await UpdaterControlClient.SendAsync("CHECK", TimeSpan.FromSeconds(5), pipe))!.Ok.Should().BeTrue();

        state.TakeUpdateNowRequest().Should().BeTrue();
        state.TakeUpdateNowRequest().Should().BeFalse("the request is consumed once");
        state.TakeCheckRequest().Should().BeTrue();
    }

    [Fact]
    public async Task Snooze_IsCappedAndClearable()
    {
        var (server, state, pipe) = await StartAsync(admin: true);
        await using var _ = server;

        await UpdaterControlClient.SendAsync("SNOOZE 100000", TimeSpan.FromSeconds(5), pipe);
        state.SnoozedUntil.Should().Be(Now.AddHours(24));

        await UpdaterControlClient.SendAsync("SNOOZE 0", TimeSpan.FromSeconds(5), pipe);
        state.SnoozedUntil.Should().BeNull();
    }

    [Fact]
    public async Task UpdateNow_ClearsAnActiveSnooze()
    {
        var (server, state, pipe) = await StartAsync(admin: true);
        await using var _ = server;
        await UpdaterControlClient.SendAsync("SNOOZE 60", TimeSpan.FromSeconds(5), pipe);

        await UpdaterControlClient.SendAsync("UPDATE_NOW", TimeSpan.FromSeconds(5), pipe);

        state.SnoozedUntil.Should().BeNull();
    }

    [Theory]
    [InlineData("FORMAT C:")]
    [InlineData("")]
    [InlineData("SNOOZE abc")]
    public async Task UnknownOrMalformedCommands_AreRejected(string command)
    {
        var (server, _, pipe) = await StartAsync(admin: true);
        await using var _ = server;

        var reply = await UpdaterControlClient.SendAsync(command, TimeSpan.FromSeconds(5), pipe);

        reply!.Ok.Should().BeFalse();
    }

    [Fact]
    public async Task OversizedCommands_AreRejected()
    {
        var (server, state, pipe) = await StartAsync(admin: true);
        await using var _ = server;

        var reply = await UpdaterControlClient.SendAsync("SNOOZE " + new string('1', 5000), TimeSpan.FromSeconds(5), pipe);

        // The server may drop the connection before the client finishes writing, so no reply is also a rejection.
        (reply?.Ok ?? false).Should().BeFalse();
        state.SnoozedUntil.Should().BeNull();
        (await UpdaterControlClient.SendAsync("STATUS", TimeSpan.FromSeconds(5), pipe))!.Ok.Should().BeTrue("the server keeps serving");
    }

    [Fact]
    public async Task Client_ReturnsNullWhenTheUpdaterIsNotRunning()
    {
        var reply = await UpdaterControlClient.SendAsync("STATUS", TimeSpan.FromMilliseconds(300), UniquePipe());

        reply.Should().BeNull();
    }

    [Fact]
    public async Task WaitAsync_WakesWhenARequestArrives()
    {
        var state = new UpdaterControlState();
        var waiting = state.WaitAsync(TimeSpan.FromMinutes(10), CancellationToken.None);

        state.RequestCheck();

        (await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5)))).Should().Be(waiting);
    }
}

public sealed class UpdaterStatusTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NoStatus_MeansTheServiceIsNotRunning() =>
        UpdaterStatusText.State(null).Should().Contain("not running");

    [Theory]
    [InlineData("idle", "Up to date")]
    [InlineData("waiting", "safe moment")]
    [InlineData("applying", "Applying")]
    [InlineData("disabled", "off")]
    public void KnownStates_AreWorded(string state, string expected) =>
        UpdaterStatusText.State(new UpdaterStatus(state, "1.0.0", null, null, Now)).Should().Contain(expected);

    [Fact]
    public void Pending_ShowsNoneOrTheVersion()
    {
        UpdaterStatusText.Pending(new UpdaterStatus("idle", "1.0.0", null, null, Now)).Should().Be("None");
        UpdaterStatusText.Pending(new UpdaterStatus("waiting", "1.0.0", "2.0.0", null, Now)).Should().Be("2.0.0");
    }

    [Fact]
    public void Snooze_OnlyShowsWhileInTheFuture()
    {
        UpdaterStatusText.Snooze(new UpdaterStatus("idle", "1.0.0", null, null, Now, Now.AddHours(1)), Now).Should().StartWith("Paused until");
        UpdaterStatusText.Snooze(new UpdaterStatus("idle", "1.0.0", null, null, Now, Now.AddHours(-1)), Now).Should().Be("Not paused");
        UpdaterStatusText.Snooze(null, Now).Should().Be("Not paused");
    }
}
