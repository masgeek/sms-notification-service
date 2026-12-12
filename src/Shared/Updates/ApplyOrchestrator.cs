using System.ServiceProcess;

namespace FeeSyncer.Shared;

public enum ApplyOutcome
{
    Applied,
    RolledBack,
    Deferred,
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

    public async Task<ApplyResult> ApplyAsync(PendingUpdate pending, TimeSpan healthWindow, CancellationToken ct)
    {
        if (!_layout.IsStaged(pending.Version))
        {
            _state.ClearPending();
            return new ApplyResult(ApplyOutcome.Failed, $"Staged files for {pending.Version} are missing.");
        }

        if (!await IsIdleAsync(ct).ConfigureAwait(false))
            return new ApplyResult(ApplyOutcome.Deferred, "A service is busy.");

        var previous = _layout.CurrentVersion() ?? pending.From;
        var attempts = (_state.LoadApply() is { } prior && prior.To == pending.Version ? prior.Attempts : 0) + 1;
        _state.SaveApply(new ApplyRecord(previous, pending.Version, attempts, _now()));
        _state.MarkRestartIntent();

        var stopped = await _restarter.StopAllAsync(_services, ct).ConfigureAwait(false);
        if (!stopped.Success)
        {
            // Nothing was swapped; bring the services back and try again later.
            await _restarter.StartAllAsync(_services, ct).ConfigureAwait(false);
            _state.ClearRestartIntent();
            _state.ClearApply();
            return new ApplyResult(ApplyOutcome.Deferred, $"{stopped.FailedService} did not stop in time.");
        }

        try
        {
            _layout.Swap(pending.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await _restarter.StartAllAsync(_services, ct).ConfigureAwait(false);
            _state.ClearRestartIntent();
            _state.ClearApply();
            return new ApplyResult(ApplyOutcome.Failed, $"Swap failed: {ex.Message}");
        }

        var started = await _restarter.StartAllAsync(_services, ct).ConfigureAwait(false);
        if (!started.Success)
            return await RollBackAsync(pending, previous, $"{started.FailedService} did not start", ct).ConfigureAwait(false);

        return await WatchHealthAsync(pending, previous, healthWindow, ct).ConfigureAwait(false);
    }

    /// <summary>Resumes an apply that was interrupted (for example by a reboot): re-checks health or rolls back.</summary>
    public async Task<ApplyResult?> RecoverAsync(TimeSpan healthWindow, CancellationToken ct)
    {
        if (_state.LoadApply() is not { } apply)
            return null;

        var pending = _state.LoadPending() ?? new PendingUpdate(apply.To, apply.From, apply.StartedAt, false);
        if (_layout.CurrentVersion() != apply.To)
        {
            _state.ClearApply();
            _state.ClearRestartIntent();
            return null;
        }

        if (apply.Attempts >= 3)
            return await RollBackAsync(pending, apply.From, "too many unhealthy starts", ct).ConfigureAwait(false);

        _state.SaveApply(apply with { Attempts = apply.Attempts + 1 });
        return await WatchHealthAsync(pending, apply.From, healthWindow, ct).ConfigureAwait(false);
    }

    private async Task<ApplyResult> WatchHealthAsync(PendingUpdate pending, string previous, TimeSpan window, CancellationToken ct)
    {
        var deadline = _now() + window;
        while (true)
        {
            var problem = await FindProblemAsync(pending.Version, ct).ConfigureAwait(false);
            if (problem is not null)
                return await RollBackAsync(pending, previous, problem, ct).ConfigureAwait(false);

            if (_now() >= deadline)
                break;

            await _delay(PollInterval, ct).ConfigureAwait(false);
        }

        _state.ClearApply();
        _state.ClearPending();
        _state.ClearRestartIntent();
        _layout.Prune([pending.Version, previous]);
        return new ApplyResult(ApplyOutcome.Applied, $"Updated to {pending.Version}.");
    }

    private async Task<string?> FindProblemAsync(string targetVersion, CancellationToken ct)
    {
        foreach (var service in _services)
        {
            var status = _control.GetStatus(service);
            if (status is null)
                continue; // optional service not installed

            if (status != ServiceControllerStatus.Running)
                return $"{service} is {status}";

            var reported = await _probe.QueryAsync(service, ct).ConfigureAwait(false);
            if (reported is not null && reported.Version != targetVersion)
                return $"{service} reports {reported.Version}, expected {targetVersion}";
        }

        return null;
    }

    private async Task<ApplyResult> RollBackAsync(PendingUpdate pending, string previous, string reason, CancellationToken ct)
    {
        AppLogger.Warn("Updater", $"Rolling back {pending.Version} to {previous}: {reason}");
        _state.Quarantine(pending.Version);
        _state.ClearPending();

        try
        {
            await _restarter.StopAllAsync(_services, ct).ConfigureAwait(false);
            _layout.Swap(previous);
            await _restarter.StartAllAsync(_services, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _state.ClearApply();
            _state.ClearRestartIntent();
            return new ApplyResult(ApplyOutcome.Failed, $"Rollback failed ({reason}): {ex.Message}");
        }

        _state.ClearApply();
        _state.ClearRestartIntent();
        return new ApplyResult(ApplyOutcome.RolledBack, $"{pending.Version} quarantined: {reason}.");
    }
}
