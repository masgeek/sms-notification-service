using System.ServiceProcess;
using FeeSyncer.Shared;
using FluentAssertions;
using Xunit;

namespace FeeSyncer.Tray.Tests;

public class ServiceRestarterTests
{
    private sealed class FakeControl : IServiceControl
    {
        public List<string> Calls { get; } = [];
        public HashSet<string> NotInstalled { get; } = [];
        public HashSet<string> FailStop { get; } = [];
        public HashSet<string> FailStart { get; } = [];

        public ServiceControllerStatus? GetStatus(string serviceName)
            => NotInstalled.Contains(serviceName) ? null : ServiceControllerStatus.Running;

        public Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add($"stop:{serviceName}");
            return Task.FromResult(!FailStop.Contains(serviceName));
        }

        public Task<bool> StartAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add($"start:{serviceName}");
            return Task.FromResult(!FailStart.Contains(serviceName));
        }
    }

    private static ServiceRestarter Create(FakeControl control)
        => new(control, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

    private static readonly string[] Services = ["FeeSyncer.Sms", "FeeSyncer.Agent"];

    [Fact]
    public async Task StopAll_StopsInReverseOrder()
    {
        var control = new FakeControl();

        var result = await Create(control).StopAllAsync(Services, CancellationToken.None);

        result.Success.Should().BeTrue();
        control.Calls.Should().Equal("stop:FeeSyncer.Agent", "stop:FeeSyncer.Sms");
    }

    [Fact]
    public async Task StopAll_HaltsAtFirstFailureAndReportsIt()
    {
        var control = new FakeControl();
        control.FailStop.Add("FeeSyncer.Agent");

        var result = await Create(control).StopAllAsync(Services, CancellationToken.None);

        result.Should().Be(new ServiceRestartResult(false, "FeeSyncer.Agent", "stop"));
        control.Calls.Should().Equal("stop:FeeSyncer.Agent");
    }

    [Fact]
    public async Task StartAll_StartsInOrder()
    {
        var control = new FakeControl();

        var result = await Create(control).StartAllAsync(Services, CancellationToken.None);

        result.Success.Should().BeTrue();
        control.Calls.Should().Equal("start:FeeSyncer.Sms", "start:FeeSyncer.Agent");
    }

    [Fact]
    public async Task StartAll_SkipsServicesThatAreNotInstalled()
    {
        var control = new FakeControl();
        control.NotInstalled.Add("FeeSyncer.Agent");

        var result = await Create(control).StartAllAsync(Services, CancellationToken.None);

        result.Success.Should().BeTrue();
        control.Calls.Should().Equal("start:FeeSyncer.Sms");
    }

    [Fact]
    public async Task StartAll_HaltsAtFirstFailureAndReportsIt()
    {
        var control = new FakeControl();
        control.FailStart.Add("FeeSyncer.Sms");

        var result = await Create(control).StartAllAsync(Services, CancellationToken.None);

        result.Should().Be(new ServiceRestartResult(false, "FeeSyncer.Sms", "start"));
        control.Calls.Should().Equal("start:FeeSyncer.Sms");
    }

    [Fact]
    public void ScmServiceControl_ReportsNullForUnknownService()
    {
        new ScmServiceControl().GetStatus("FeeSyncer.DoesNotExist.Test").Should().BeNull();
    }

    [Fact]
    public async Task ScmServiceControl_StopOfUnknownServiceIsSuccessAndStartIsFailure()
    {
        var scm = new ScmServiceControl();
        var timeout = TimeSpan.FromSeconds(1);

        (await scm.StopAsync("FeeSyncer.DoesNotExist.Test", timeout, CancellationToken.None)).Should().BeTrue();
        (await scm.StartAsync("FeeSyncer.DoesNotExist.Test", timeout, CancellationToken.None)).Should().BeFalse();
    }
}
