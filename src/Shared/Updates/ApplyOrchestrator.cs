using System.ServiceProcess;

namespace FeeSyncer.Shared;

public enum ApplyOutcome
{
    Applied,
    RolledBack,

    /// <summary>A service is busy; nothing was changed. Retry later.</summary>
    Deferred,

    /// <summary>A service did not stop in time; services were restarted unchanged. Counts as a failed attempt.</summary>
    StopFailed,

    Failed,
}

public sealed record ApplyResult(ApplyOutcome Outcome, string Message);

public interface IStatusProbe
{
    Task<BusyStatus?> QueryAsync(string serviceName, CancellationToken cancellationToken);
}

public sealed class PipeStatusProbe : IStatusProbe
{
    public Task<BusyStatus?> QueryAsync(string serviceName, CancellationToken cancellationToken) =>
        BusyStatusClient.QueryAsync(StatusPipe.NameFor(serviceName), TimeSpan.FromSeconds(3), cancellationToken);
}

/// <summary>
/// Drains and restarts the FeeSyncer services around a version swap, then watches health and rolls back
/// by flipping the junction. Time is injected so the whole flow is testable without waiting.
/// </summary>
public sealed class ApplyOrchestrator
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleRecheck = TimeSpan.FromSeconds(30);

    private readonly VersionLayout _layout;
    private readonly UpdateStateStore _state;
    private readonly ServiceRestarter _restarter;
    private readonly IServiceControl _control;
    private readonly IStatusProbe _probe;
    private readonly IReadOnlyList<string> _services;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public ApplyOrchestrator(
        VersionLayout layout,
        UpdateStateStore state,
        ServiceRestarter restarter,
        IServiceControl control,
        IStatusProbe probe,
        IReadOnlyList<string> services,
        Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _layout = layout;
        _state = state;
        _restarter = restarter;
        _control = control;
        _probe = probe;
        _services = services;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    /// <summary>True when every installed service reports idle twice, 30 s apart (the busy gate).</summary>
    public async Task<bool> IsIdleAsync(CancellationToken ct)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            if (pass > 0)
                await _delay(IdleRecheck, ct).ConfigureAwait(false);

            foreach (var service in _services)
            {
                if (_control.GetStatus(service) is not ServiceControllerStatus.Running)
                    continue;

                var status = await _probe.QueryAsync(service, ct).ConfigureAwait(false);
                if (status is null || status.Busy)
                    return false; // no answer from a running service is treated as busy
            }
        }

        return true;
    }

    private static readonly TimeSpan NullProbeSettle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RecoveryStartGrace = TimeSpan.FromMinutes(5);

    public async Task<ApplyResult> ApplyAsync(PendingUpdate pending, TimeSpan healthWindow, CancellationToken ct)
    {
        if (!_layout.IsStaged(pending.Version))
        {
            _state.ClearPending();
            return new ApplyResult(ApplyOutcome.Failed, $"Staged files for {pending.Version} are missing.");
        }

        // Re-check at apply time: a manual install or a quarantine may have happened since staging.
        var current = _layout.CurrentVersion();
        if (current is not null && Version.TryParse(current, out var installed) &&
            Version.TryParse(pending.Version, out var target) && target <= installed)
        {
            _state.ClearPending();
            return new ApplyResult(ApplyOutcome.Failed, $"{pending.Version} is not newer than the installed {current}.");
        }

        if (_state.LoadQuarantine().Contains(pending.Version))
        {
            _state.ClearPending();
            return new ApplyResult(ApplyOutcome.Failed, $"{pending.Version} is quarantined.");
        }

        if (!await IsIdleAsync(ct).ConfigureAwait(false))
            return new ApplyResult(ApplyOutcome.Deferred, "A service is busy.");

        // Only services that are up now are restarted and health-checked; one that an admin stopped stays stopped.
        var active = ActiveServices();
        var previous = current ?? pending.From;
        var attempts = (_state.LoadApply() is { } prior && prior.To == pending.Version ? prior.Attempts : 0) + 1;
        _state.SaveApply(new ApplyRecord(previous, pending.Version, attempts, _now(), [.. active]));
        _state.MarkRestartIntent();

        try
        {
            var stopped = await _restarter.StopAllAsync(_services, ct).ConfigureAwait(false);
            if (!stopped.Success)
            {
                await RestoreServicesAsync(active).ConfigureAwait(false);
                _state.ClearRestartIntent();
                _state.ClearApply();
                return new ApplyResult(ApplyOutcome.StopFailed, $"{stopped.FailedService} did not stop in time.");
            }

            try
            {
                _layout.Swap(pending.Version);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RestoreServicesAsync(active).ConfigureAwait(false);
                _state.ClearRestartIntent();
                _state.ClearApply();
                return new ApplyResult(ApplyOutcome.Failed, $"Swap failed: {ex.Message}");
            }

            var started = await _restarter.StartAllAsync(active, ct).ConfigureAwait(false);
            if (!started.Success)
                return await RollBackAsync(pending, previous, active, $"{started.FailedService} did not start", ct).ConfigureAwait(false);

            return await WatchHealthAsync(pending, previous, active, healthWindow, TimeSpan.Zero, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The Updater is being stopped mid-apply. apply.json stays so the next start can finish or roll back,
            // but the services must never be left stopped.
            await RestoreServicesAsync(active).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Runs when the Updater starts. Repairs a missing <c>current</c> junction, restarts services an interrupted
    /// apply left stopped, then confirms health or rolls back.
    /// </summary>
    public async Task<ApplyResult?> RecoverAsync(TimeSpan healthWindow, CancellationToken ct)
    {
        if (_state.LoadApply() is not { } apply)
            return null;

        var active = apply.Active is { Length: > 0 } recorded ? recorded : [.. _services];

        try
        {
            if (_layout.CurrentVersion() is null && _layout.IsStaged(apply.From))
            {
                AppLogger.Warn("Updater", $"The current junction is missing; restoring {apply.From}.");
                _layout.Swap(apply.From);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ApplyResult(ApplyOutcome.Failed, $"Could not restore the current version: {ex.Message}");
        }

        if (_state.HasRestartIntent)
            await RestoreServicesAsync(active).ConfigureAwait(false);

        var pending = _state.LoadPending() ?? new PendingUpdate(apply.To, apply.From, apply.StartedAt, false);
        if (_layout.CurrentVersion() != apply.To)
        {
            // The swap never happened.
            _state.ClearApply();
            _state.ClearRestartIntent();
            return null;
        }

        if (apply.Attempts >= 3)
            return await RollBackAsync(pending, apply.From, active, "too many unhealthy starts", ct).ConfigureAwait(false);

        _state.SaveApply(apply with { Attempts = apply.Attempts + 1 });
        return await WatchHealthAsync(pending, apply.From, active, healthWindow, RecoveryStartGrace, ct).ConfigureAwait(false);
    }

    private List<string> ActiveServices() =>
        [.. _services.Where(s => _control.GetStatus(s) is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)];

    private async Task RestoreServicesAsync(IReadOnlyList<string> active)
    {
        try
        {
            await _restarter.StartAllAsync(active, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("Updater", $"Could not restart services: {ex.Message}");
        }
    }

    private async Task<ApplyResult> WatchHealthAsync(
        PendingUpdate pending,
        string previous,
        IReadOnlyList<string> active,
        TimeSpan window,
        TimeSpan startGrace,
        CancellationToken ct)
    {
        var start = _now();
        var graceEnd = start + startGrace;
        var settleEnd = start + NullProbeSettle;
        var deadline = start + startGrace + window;

        while (true)
        {
            var now = _now();
            var problem = await FindProblemAsync(pending.Version, active, now < graceEnd, now >= settleEnd, ct).ConfigureAwait(false);
            if (problem is not null)
                return await RollBackAsync(pending, previous, active, problem, ct).ConfigureAwait(false);

            if (now >= deadline)
                break;

            await _delay(PollInterval, ct).ConfigureAwait(false);
        }

        _state.ClearApply();
        _state.ClearPending();
        _state.ClearRestartIntent();
        _layout.Prune([pending.Version, previous]);
        return new ApplyResult(ApplyOutcome.Applied, $"Updated to {pending.Version}.");
    }

    private async Task<string?> FindProblemAsync(
        string targetVersion,
        IReadOnlyList<string> active,
        bool inStartGrace,
        bool pastSettle,
        CancellationToken ct)
    {
        foreach (var service in active)
        {
            var status = _control.GetStatus(service);
            if (status is null)
                continue; // removed meanwhile

            if (status != ServiceControllerStatus.Running)
            {
                // Delayed-auto services may still be coming up after a reboot.
                if (inStartGrace && status is ServiceControllerStatus.StartPending or ServiceControllerStatus.Stopped)
                    continue;

                return $"{service} is {status}";
            }

            var reported = await _probe.QueryAsync(service, ct).ConfigureAwait(false);
            if (reported is null)
            {
                if (pastSettle && !inStartGrace)
                    return $"{service} does not answer its status pipe";

                continue;
            }

            if (reported.Version != targetVersion)
                return $"{service} reports {reported.Version}, expected {targetVersion}";
        }

        return null;
    }

    private async Task<ApplyResult> RollBackAsync(
        PendingUpdate pending,
        string previous,
        IReadOnlyList<string> active,
        string reason,
        CancellationToken ct)
    {
        AppLogger.Warn("Updater", $"Rolling back {pending.Version} to {previous}: {reason}");
        _state.Quarantine(pending.Version);
        _state.ClearPending();

        string? failure = null;
        try
        {
            await _restarter.StopAllAsync(_services, ct).ConfigureAwait(false);
            _layout.Swap(previous);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = ex.Message;
        }
        finally
        {
            // Whatever happened, bring the services back; with a missing junction RecoverAsync repairs it on next start.
            await RestoreServicesAsync(active).ConfigureAwait(false);
        }

        if (failure is not null)
            return new ApplyResult(ApplyOutcome.Failed, $"Rollback failed ({reason}): {failure}");

        _state.ClearApply();
        _state.ClearRestartIntent();
        return new ApplyResult(ApplyOutcome.RolledBack, $"{pending.Version} quarantined: {reason}.");
    }
}
