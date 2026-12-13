using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.ServiceProcess;
using FeeSyncer.Shared;

namespace FeeSyncer.Updater;

/// <summary>
/// Debug-only switches for testing the Updater on a developer machine without real services, a real signing key
/// or the production update host. In Release builds every member returns the production value and the simulator
/// is compiled out, so none of this can change production behaviour. See docs/silent-auto-updater-dev.md.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DevOverrides
{
    /// <summary>Debug runs execute as the developer, who must not be locked out of the protected state folder.</summary>
    public static System.Security.Principal.SecurityIdentifier[] ExtraStateOwners() =>
#if DEBUG
        System.Security.Principal.WindowsIdentity.GetCurrent().User is { } user ? [user] : [];
#else
        [];
#endif

    public static string StateDir(string normal) =>
#if DEBUG
        Env("FEESYNCER_DEV_STATE_DIR") ?? normal;
#else
        normal;
#endif

    public static string SettingsPath(string normal, string stateDir) =>
#if DEBUG
        Env("FEESYNCER_DEV_STATE_DIR") is not null ? Path.Combine(stateDir, "updatersettings.json") : normal;
#else
        normal;
#endif

    public static ManifestSignatureVerifier Verifier() =>
#if DEBUG
        Env("FEESYNCER_DEV_UPDATE_KEY") is { } key ? ManifestSignatureVerifier.FromBase64([key]) : ManifestSignatureVerifier.Production;
#else
        ManifestSignatureVerifier.Production;
#endif

    public static IReadOnlyList<string>? ManifestUrls() =>
#if DEBUG
        Env("FEESYNCER_DEV_MANIFEST_URL") is { } url ? [url] : null;
#else
        null;
#endif

    public static InstallInfo ApplyLayout(InstallInfo install) =>
#if DEBUG
        Env("FEESYNCER_DEV_LAYOUT") == "1" ? install with { LayoutVersion = InstallInfo.SupportedLayoutVersion } : install;
#else
        install;
#endif

    /// <summary>Lets the control pipe accept commands from a non-elevated dev shell.</summary>
    public static Func<NamedPipeServerStream, bool>? ControlAdminCheck() =>
#if DEBUG
        Env("FEESYNCER_DEV_ALLOW_CONTROL") == "1" ? _ => true : null;
#else
        null;
#endif

    public static IServiceControl? ServiceControl(VersionLayout layout, string stateDir, IReadOnlyList<string> services) =>
#if DEBUG
        Simulator(layout, stateDir, services);
#else
        null;
#endif

    public static IStatusProbe? StatusProbe(VersionLayout layout, string stateDir, IReadOnlyList<string> services) =>
#if DEBUG
        Simulator(layout, stateDir, services);
#else
        null;
#endif

    /// <summary>A simulated dev run (FEESYNCER_DEV_STATE_DIR) must not rewrite the developer's real uninstall entry.</summary>
    public static IInstallRegistry InstallRegistry() =>
#if DEBUG
        Env("FEESYNCER_DEV_STATE_DIR") is not null ? new NullInstallRegistry() : new WindowsInstallRegistry();
#else
        new WindowsInstallRegistry();
#endif

#if DEBUG
    private static DevServiceSimulator? _simulator;

    private static string? Env(string name) =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)) ? null : Environment.GetEnvironmentVariable(name);

    private static DevServiceSimulator? Simulator(VersionLayout layout, string stateDir, IReadOnlyList<string> services) =>
        Env("FEESYNCER_DEV_FAKE_SERVICES") == "1"
            ? _simulator ??= new DevServiceSimulator(layout, stateDir, services, Env("FEESYNCER_DEV_BAD_VERSION"))
            : null;
#endif
}

#if DEBUG
/// <summary>
/// Stands in for the Sms and Agent services: start/stop take effect instantly, the status probe reports the
/// version of the <c>current</c> junction, <c>dev-busy.txt</c> in the state folder makes both report busy, and a
/// release equal to FEESYNCER_DEV_BAD_VERSION "crashes" 20 s after it starts so the rollback path can be seen.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DevServiceSimulator : IServiceControl, IStatusProbe
{
    private static readonly TimeSpan CrashAfter = TimeSpan.FromSeconds(20);

    private readonly VersionLayout _layout;
    private readonly string _stateDir;
    private readonly string? _badVersion;
    private readonly ConcurrentDictionary<string, (bool Running, string Version, DateTimeOffset Since)> _services = new();

    public DevServiceSimulator(VersionLayout layout, string stateDir, IReadOnlyList<string> services, string? badVersion)
    {
        _layout = layout;
        _stateDir = stateDir;
        _badVersion = badVersion;
        foreach (var name in services)
            _services[name] = (true, layout.CurrentVersion() ?? "0.0.0", DateTimeOffset.UtcNow);
    }

    public ServiceControllerStatus? GetStatus(string serviceName)
    {
        if (!_services.TryGetValue(serviceName, out var state))
            return null;

        if (!state.Running)
            return ServiceControllerStatus.Stopped;

        var crashed = state.Version == _badVersion && DateTimeOffset.UtcNow - state.Since >= CrashAfter;
        return crashed ? ServiceControllerStatus.Stopped : ServiceControllerStatus.Running;
    }

    public async Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        if (_services.TryGetValue(serviceName, out var state))
            _services[serviceName] = state with { Running = false };

        AppLogger.Info("DevSim", $"{serviceName} stopped");
        return true;
    }

    public async Task<bool> StartAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        var version = _layout.CurrentVersion() ?? "0.0.0";
        _services[serviceName] = (true, version, DateTimeOffset.UtcNow);
        AppLogger.Info("DevSim", $"{serviceName} started on version {version}");
        return true;
    }

    public Task<BusyStatus?> QueryAsync(string serviceName, CancellationToken cancellationToken)
    {
        if (GetStatus(serviceName) != ServiceControllerStatus.Running || !_services.TryGetValue(serviceName, out var state))
            return Task.FromResult<BusyStatus?>(null);

        var busy = File.Exists(Path.Combine(_stateDir, "dev-busy.txt"));
        return Task.FromResult<BusyStatus?>(new BusyStatus(serviceName, state.Version, busy, busy ? ["dev-busy"] : [], DateTimeOffset.UtcNow));
    }
}
#endif

#if DEBUG
internal sealed class NullInstallRegistry : IInstallRegistry
{
    public bool KeyExists(string subKey, RegistryViewKind view) => false;

    public string? GetString(string subKey, string name, RegistryViewKind view) => null;

    public void SetString(string subKey, string name, string value, RegistryViewKind view)
    {
    }
}
#endif
