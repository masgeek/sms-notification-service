namespace FeeSyncer.Shared;

public enum ApplyAction
{
    /// <summary>Nothing to do (no pending update, or waiting for a natural restart).</summary>
    None,

    /// <summary>Run the controlled restart now.</summary>
    ApplyNow,

    /// <summary>Re-check after <see cref="ApplyDecision.RetryIn"/>.</summary>
    Wait,
}

public sealed record ApplyDecision(ApplyAction Action, TimeSpan? RetryIn, string Reason)
{
    public static ApplyDecision Idle(string reason) => new(ApplyAction.None, null, reason);
    public static ApplyDecision Now(string reason) => new(ApplyAction.ApplyNow, null, reason);
    public static ApplyDecision After(TimeSpan delay, string reason) => new(ApplyAction.Wait, delay, reason);
}

/// <summary>Pure decision: when should a staged update be applied? Keeps <see cref="ApplyMode"/> rules testable.</summary>
public static class ApplyScheduler
{
    public static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(2);

    public static ApplyDecision Decide(
        UpdaterSettings settings,
        PendingUpdate? pending,
        DateTimeOffset now,
        TimeZoneInfo timeZone,
        bool busy,
        DateTimeOffset? snoozedUntil = null,
        bool forceNow = false)
    {
        if (pending is null)
            return ApplyDecision.Idle("no pending update");

        if (!forceNow && snoozedUntil is { } until && now < until)
            return ApplyDecision.After(until - now, "snoozed");

        var mode = forceNow ? ApplyMode.Immediate : settings.ApplyMode;
        var age = now - pending.StagedAt;

        if (mode == ApplyMode.Immediate)
        {
            // Urgent releases get twice the wait; the busy gate is never skipped.
            var maxWait = TimeSpan.FromMinutes(Math.Max(1, settings.ImmediateMaxWaitMinutes)) * (pending.Urgent ? 2 : 1);
            if (!busy)
                return ApplyDecision.Now("applying immediately (mode Immediate)");

            if (forceNow || age < maxWait)
                return ApplyDecision.After(BusyRetry, "services busy; retrying");

            // Waited long enough: fall back to AtRestart rules for this release.
            mode = ApplyMode.AtRestart;
        }

        if (mode == ApplyMode.AtRestart)
        {
            var overdue = pending.Urgent || age >= TimeSpan.FromDays(Math.Max(1, settings.MaxPendingDays));
            if (!overdue)
                return ApplyDecision.Idle("waiting for the next restart");
        }

        var window = settings.Window;
        if (!window.IsOpen(now, timeZone))
            return ApplyDecision.After(window.UntilOpen(now, timeZone), "waiting for the maintenance window");

        return busy
            ? ApplyDecision.After(BusyRetry, "services busy; retrying within the window")
            : ApplyDecision.Now("applying in the maintenance window");
    }
}
