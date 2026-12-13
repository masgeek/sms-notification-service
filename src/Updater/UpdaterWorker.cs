using FeeSyncer.Shared;

namespace FeeSyncer.Updater;

internal sealed class UpdaterWorker(
    UpdaterEngine engine,
    ApplyOrchestrator orchestrator,
    UpdateStateStore state,
    VersionLayout layout,
    UpdaterControlState control,
    UpdaterStatusHolder status,
    InstallInfo install,
    IInstallRegistry registry,
    UpdateAlerter alerter,
    string settingsPath,
    ILogger<UpdaterWorker> logger) : BackgroundService
{
    private const int MaxApplyFailures = 3;
    private const int CheckFailuresBeforeAlert = 4;
    private static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(30);

    private int _checkFailures;
    private string? _lastAlert;
    private UpdateAlert? _lastAlertRecord;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("[Updater] FeeSyncer.Updater {Version} started; app root {Root}", VersionHelper.GetCurrentVersion(), install.AppRoot);

        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        logger.LogInformation("[Updater] stopped");
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var settings = UpdaterSettings.Load(settingsPath);
        var health = TimeSpan.FromMinutes(Math.Max(1, settings.HealthCheckMinutes));

        var recovered = await orchestrator.RecoverAsync(health, ct);
        SyncInstallRegistration();
        if (recovered is not null)
        {
            if (recovered.Outcome is ApplyOutcome.RolledBack or ApplyOutcome.Failed)
                await AlertAsync("rollback", layout.CurrentVersion() ?? "unknown", recovered.Message, ct);

            Report("idle", recovered.Message);
        }

        if (install.LayoutVersion != InstallInfo.SupportedLayoutVersion || layout.CurrentVersion() is null)
        {
            logger.LogWarning("[Updater] FeeSyncer is not installed in the versioned layout (layout {Layout}); updates are disabled until the FeeSyncer installer migrates it", install.LayoutVersion);
            Report("disabled", "FeeSyncer must be reinstalled once with a versioned-layout installer.");
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        // AtRestart applies a staged update the next time the Updater itself starts (a reboot or restart).
        var forceApply = settings.ApplyMode == ApplyMode.AtRestart && state.LoadPending() is not null;
        var lastBusy = false;
        var failures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nextCheck = DateTimeOffset.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            settings = UpdaterSettings.Load(settingsPath);
            var now = DateTimeOffset.UtcNow;
            health = TimeSpan.FromMinutes(Math.Max(1, settings.HealthCheckMinutes));

            if (!settings.Enabled)
            {
                Report("disabled", "Automatic updates are turned off.");
                await control.WaitAsync(TimeSpan.FromMinutes(5), ct);
                continue;
            }

            var updateNow = control.TakeUpdateNowRequest();
            if (updateNow)
                forceApply = true;

            if (control.TakeCheckRequest() || updateNow || now >= nextCheck)
            {
                await CheckAsync(settings, ct);
                nextCheck = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Math.Max(5, settings.CheckIntervalMinutes));
            }

            var pending = state.LoadPending();

            // "Update now" with nothing staged must not linger and force the next release outside its rules.
            if (pending is null)
                forceApply = false;

            var decision = ApplyScheduler.Decide(settings, pending, now, TimeZoneInfo.Local, lastBusy, control.SnoozedUntil, forceApply);

            var wait = nextCheck - DateTimeOffset.UtcNow;
            switch (decision.Action)
            {
                case ApplyAction.ApplyNow:
                    Report("applying", decision.Reason);
                    ApplyResult result;
                    try
                    {
                        result = await orchestrator.ApplyAsync(pending!, health, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "[Updater] Apply threw");
                        result = new ApplyResult(ApplyOutcome.Failed, $"Apply failed unexpectedly: {ex.Message}");
                    }

                    if (result.Outcome == ApplyOutcome.RolledBack)
                        await AlertAsync("rollback", pending!.Version, result.Message, ct);

                    if (result.Outcome is ApplyOutcome.Applied or ApplyOutcome.RolledBack)
                        SyncInstallRegistration();

                    lastBusy = result.Outcome == ApplyOutcome.Deferred;
                    logger.LogInformation("[Updater] Apply {Outcome}: {Message}", result.Outcome, result.Message);
                    Report(lastBusy ? "waiting" : "idle", result.Message);

                    if (lastBusy)
                    {
                        wait = ApplyScheduler.BusyRetry;
                        break;
                    }

                    forceApply = false;
                    if (result.Outcome is ApplyOutcome.Failed or ApplyOutcome.StopFailed)
                    {
                        // Do not restart the services every few minutes for an update that keeps failing.
                        failures[pending!.Version] = failures.GetValueOrDefault(pending.Version) + 1;
                        if (failures[pending.Version] >= MaxApplyFailures)
                        {
                            logger.LogError("[Updater] Giving up on {Version} after {Count} failed attempts", pending.Version, MaxApplyFailures);
                            state.Quarantine(pending.Version);
                            state.ClearPending();
                            await AlertAsync("quarantined", pending.Version, $"Skipped after {MaxApplyFailures} failed attempts: {result.Message}", ct);
                            Report("idle", $"{pending.Version} was skipped after repeated failures.");
                        }
                        else
                        {
                            wait = FailureRetry;
                        }
                    }
                    else
                    {
                        failures.Remove(pending!.Version);
                    }

                    break;
                case ApplyAction.Wait:
                    Report("waiting", decision.Reason);
                    if (decision.RetryIn is { } retry && retry < wait)
                        wait = retry;
                    break;
                default:
                    Report("idle", decision.Reason);
                    break;
            }

            await control.WaitAsync(wait < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : wait, ct);
        }
    }

    // Apps & features shows what Inno wrote at install time; keep it on the version the junction actually runs.
    private void SyncInstallRegistration()
    {
        if (layout.CurrentVersion() is { } version)
            InstallRegistration.Sync(registry, version, message => logger.LogWarning("[Updater] {Message}", message));
    }

    private async Task CheckAsync(UpdaterSettings settings, CancellationToken ct)
    {
        var identity = new UpdaterIdentity(
            layout.CurrentVersion() ?? install.InstalledVersion ?? "0.0.0",
            install.Flavor,
            null,
            VersionHelper.GetCurrentVersion(),
            install.MachineId);

        try
        {
            var result = await engine.CheckAndStageAsync(settings, identity, ct);
            logger.LogInformation("[Updater] Check {Outcome}: {Message}", result.Outcome, result.Message);
            Report("idle", result.Message);
            await TrackCheckAsync(result.Outcome == StageOutcome.Failed, result.Message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "[Updater] Update check failed");
            Report("idle", "Update check failed; will retry.");
            await TrackCheckAsync(true, ex.Message, ct);
        }
    }

    // One alert per streak: after several failed checks in a row (about a day at the default interval), then again only after a success.
    private async Task TrackCheckAsync(bool failed, string message, CancellationToken ct)
    {
        if (!failed)
        {
            _checkFailures = 0;
            return;
        }

        if (++_checkFailures == CheckFailuresBeforeAlert)
            await AlertAsync("check-failing", layout.CurrentVersion() ?? "unknown", $"{CheckFailuresBeforeAlert} update checks in a row failed. Last error: {message}", ct);
    }

    private async Task AlertAsync(string kind, string version, string message, CancellationToken ct)
    {
        var alert = await alerter.RaiseAsync(kind, version, message, ct);
        _lastAlertRecord = alert;
        _lastAlert = $"{alert.At.ToLocalTime():yyyy-MM-dd HH:mm} {kind} {version}: {message}";
    }

    private void Report(string stateName, string message)
    {
        var snapshot = new UpdaterStatus(
            stateName,
            layout.CurrentVersion() ?? install.InstalledVersion,
            state.LoadPending()?.Version,
            message,
            DateTimeOffset.UtcNow,
            control.SnoozedUntil,
            state.LoadPending()?.Notes,
            _lastAlert,
            VersionHelper.GetCurrentVersion(),
            _lastAlertRecord?.Kind,
            _lastAlertRecord?.Version,
            _lastAlertRecord?.At);
        status.Current = snapshot;
        try { state.WriteStatus(snapshot); }
        catch (IOException ex) { logger.LogWarning("[Updater] Could not write status.json: {Message}", ex.Message); }
    }
}

internal sealed class UpdaterStatusHolder
{
    public UpdaterStatus Current { get; set; } = new("starting", null, null, null, DateTimeOffset.UtcNow);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ControlPipeService(UpdaterControlState control, UpdaterStatusHolder status) : IHostedService
{
    private UpdaterControlServer? _server;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _server = new UpdaterControlServer(UpdaterPipe.Name, control, () => status.Current, DevOverrides.ControlAdminCheck());
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_server is not null)
            await _server.DisposeAsync();
    }
}
