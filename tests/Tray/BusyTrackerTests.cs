using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public sealed class BusyTrackerTests
{
    [Fact]
    public void IdleByDefault()
    {
        var tracker = new BusyTracker();

        tracker.IsBusy.Should().BeFalse();
        tracker.Reasons.Should().BeEmpty();
    }

    [Fact]
    public void BusyUntilEveryScopeIsDisposed()
    {
        var tracker = new BusyTracker();
        var first = tracker.Begin("sync-job");
        var second = tracker.Begin("sync-job");
        var deploy = tracker.Begin("fee-processor-deploy");

        tracker.Reasons.Should().Equal("fee-processor-deploy", "sync-job");

        first.Dispose();
        deploy.Dispose();
        tracker.IsBusy.Should().BeTrue();
        tracker.Reasons.Should().Equal("sync-job");

        second.Dispose();
        tracker.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void DisposingTwiceDoesNotUnderflow()
    {
        var tracker = new BusyTracker();
        var outer = tracker.Begin("payment");
        var scope = tracker.Begin("payment");

        scope.Dispose();
        scope.Dispose();

        tracker.IsBusy.Should().BeTrue();
        outer.Dispose();
        tracker.IsBusy.Should().BeFalse();
    }
}
