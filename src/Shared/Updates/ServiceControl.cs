using System.ServiceProcess;

namespace FeeSyncer.Shared;

/// <summary>
/// Unattended, awaitable service control for the Updater (runs as SYSTEM, so no elevation prompts).
/// Servy-managed and sc.exe-registered services are both ordinary SCM services, so start/stop go
/// through the SCM for either; registration differences stay in <see cref="ServiceMonitor"/>.
/// </summary>
public interface IServiceControl
{
    /// <summary>Current status, or null when the service is not installed.</summary>
    ServiceControllerStatus? GetStatus(string serviceName);

    /// <summary>Stops the service and waits for Stopped. True when stopped or not installed.</summary>
    Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Starts the service and waits for Running. False when not installed or it did not start in time.</summary>
    Task<bool> StartAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class ScmServiceControl : IServiceControl
{
    public ServiceControllerStatus? GetStatus(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return controller.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
        => Task.Run(() => Transition(serviceName, timeout, ServiceControllerStatus.Stopped, notInstalled: true), cancellationToken);

    public Task<bool> StartAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
        => Task.Run(() => Transition(serviceName, timeout, ServiceControllerStatus.Running, notInstalled: false), cancellationToken);

    private static bool Transition(string serviceName, TimeSpan timeout, ServiceControllerStatus target, bool notInstalled)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            controller.Refresh();

            if (controller.Status == target)
                return true;

            if (target == ServiceControllerStatus.Stopped)
            {
                if (controller.Status != ServiceControllerStatus.StopPending)
                    controller.Stop();
            }
            else if (controller.Status != ServiceControllerStatus.StartPending)
            {
                controller.Start();
            }

            controller.WaitForStatus(target, timeout);
            return true;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            AppLogger.Warn("Updater", $"{serviceName} did not reach {target} within {timeout.TotalSeconds:0}s");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            // Not installed, or the SCM refused the transition.
            AppLogger.Warn("Updater", $"{serviceName}: {ex.Message}");
            return notInstalled && GetStatusSafe(serviceName) is null;
        }
    }

    private static ServiceControllerStatus? GetStatusSafe(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return controller.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

public sealed record ServiceRestartResult(bool Success, string? FailedService, string? Step)
{
    public static ServiceRestartResult Ok { get; } = new(true, null, null);
}

/// <summary>
/// Stops and starts a set of services as one unit so a version swap can happen in between.
/// Stops in reverse order, starts in order. Never kills a process: a stop that times out is
/// reported and the caller decides (the services must drain, see plan section 5).
/// </summary>
public sealed class ServiceRestarter
{
    private readonly IServiceControl _control;
    private readonly TimeSpan _stopTimeout;
    private readonly TimeSpan _startTimeout;

    public ServiceRestarter(IServiceControl control, TimeSpan stopTimeout, TimeSpan startTimeout)
    {
        _control = control;
        _stopTimeout = stopTimeout;
        _startTimeout = startTimeout;
    }

    public async Task<ServiceRestartResult> StopAllAsync(IReadOnlyList<string> services, CancellationToken cancellationToken)
    {
        foreach (var name in services.Reverse())
        {
            AppLogger.Info("Updater", $"Stopping {name}");
            if (!await _control.StopAsync(name, _stopTimeout, cancellationToken).ConfigureAwait(false))
                return new ServiceRestartResult(false, name, "stop");
        }

        return ServiceRestartResult.Ok;
    }

    public async Task<ServiceRestartResult> StartAllAsync(IReadOnlyList<string> services, CancellationToken cancellationToken)
    {
        foreach (var name in services)
        {
            if (_control.GetStatus(name) is null)
                continue; // optional service (for example Agent) is not installed on this machine

            AppLogger.Info("Updater", $"Starting {name}");
            if (!await _control.StartAsync(name, _startTimeout, cancellationToken).ConfigureAwait(false))
                return new ServiceRestartResult(false, name, "start");
        }

        return ServiceRestartResult.Ok;
    }
}
