using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public sealed class BusyStatusPipeTests
{
    private static string UniquePipe() => "FeeSyncer.Status.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Client_ReadsTheServersCurrentSnapshot()
    {
        var busy = false;
        var pipe = UniquePipe();
        await using var server = new BusyStatusServer(pipe, () =>
            new BusyStatus("FeeSyncer.Sms", "1.2.3", busy, busy ? ["sms-batch"] : [], DateTimeOffset.UtcNow));
        server.Start();

        var idle = await BusyStatusClient.QueryAsync(pipe, TimeSpan.FromSeconds(5));
        busy = true;
        var working = await BusyStatusClient.QueryAsync(pipe, TimeSpan.FromSeconds(5));

        idle.Should().NotBeNull();
        idle!.Busy.Should().BeFalse();
        idle.Version.Should().Be("1.2.3");
        working!.Busy.Should().BeTrue();
        working.Reasons.Should().Equal("sms-batch");
    }

    [Fact]
    public async Task Client_ReturnsNullWhenNothingListens()
    {
        var result = await BusyStatusClient.QueryAsync(UniquePipe(), TimeSpan.FromMilliseconds(300));

        result.Should().BeNull();
    }

    [Fact]
    public async Task Server_ServesManyClientsInSequence()
    {
        var pipe = UniquePipe();
        await using var server = new BusyStatusServer(pipe, () =>
            new BusyStatus("FeeSyncer.Agent", "1.0.0", false, [], DateTimeOffset.UtcNow));
        server.Start();

        for (var i = 0; i < 5; i++)
            (await BusyStatusClient.QueryAsync(pipe, TimeSpan.FromSeconds(5))).Should().NotBeNull();
    }

    [Fact]
    public void PipeName_IsPerService()
    {
        StatusPipe.NameFor("FeeSyncer.Sms").Should().Be("FeeSyncer.Status.FeeSyncer.Sms");
    }
}
