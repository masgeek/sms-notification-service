using FeeSyncer.Shared;
using FeeSyncer.Shared.Logging;
using FeeSyncer.Updater;

if (args.Contains("--version") || args.Contains("-v"))
{
    Console.WriteLine(VersionHelper.GetCurrentVersion());
    return;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("[Updater] FeeSyncer.Updater runs on Windows only.");
    return;
}

var appRootArg = args.SkipWhile(a => a != "--app-root").Skip(1).FirstOrDefault();

var builder = Host.CreateApplicationBuilder(args);
SerilogLogging.Configure(
    builder.Logging,
    "Updater",
    builder.Environment.EnvironmentName,
    ConfigPathResolver.GetLogDir(),
    LogSettings.Resolve(key => builder.Configuration[key], defaults: new LogSettings { RetentionDays = 14 }),
    SerilogLogging.GetMinimumLevel(builder.Configuration["Logging:LogLevel:Default"]));

var installOrNull = InstallInfo.Read(appRootArg);
if (installOrNull is null)
{
    Console.Error.WriteLine("[Updater] FeeSyncer is not installed (no install path in the registry and no --app-root given).");
    return;
}

var install = DevOverrides.ApplyLayout(installOrNull);
var stateDir = DevOverrides.StateDir(Path.Combine(ConfigPathResolver.GetProgramDataDir(), "Updates"));
StateDirectory.Secure(stateDir, DevOverrides.ExtraStateOwners());
var paths = new UpdaterPaths(install.AppRoot, stateDir);
var services = new[] { Constants.ServiceName, Constants.AgentServiceName };

builder.Services.AddWindowsService(options => options.ServiceName = Constants.UpdaterServiceName);
builder.Services.AddSingleton(install);
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<UpdateStateStore>();
builder.Services.AddSingleton<IJunction, WindowsJunction>();
builder.Services.AddSingleton(DevOverrides.InstallRegistry());
builder.Services.AddSingleton<VersionLayout>();
builder.Services.AddSingleton<IServiceControl>(sp =>
    DevOverrides.ServiceControl(sp.GetRequiredService<VersionLayout>(), stateDir, services) ?? new ScmServiceControl());
builder.Services.AddSingleton<IStatusProbe>(sp =>
    DevOverrides.StatusProbe(sp.GetRequiredService<VersionLayout>(), stateDir, services) ?? new PipeStatusProbe());
builder.Services.AddSingleton<UpdaterControlState>();
builder.Services.AddSingleton<UpdaterStatusHolder>();
builder.Services.AddSingleton(sp => new ServiceRestarter(
    sp.GetRequiredService<IServiceControl>(), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(60)));
builder.Services.AddSingleton(sp => new ApplyOrchestrator(
    sp.GetRequiredService<VersionLayout>(),
    sp.GetRequiredService<UpdateStateStore>(),
    sp.GetRequiredService<ServiceRestarter>(),
    sp.GetRequiredService<IServiceControl>(),
    sp.GetRequiredService<IStatusProbe>(),
    services));
builder.Services.AddSingleton(sp => new UpdaterEngine(
    new HttpClient { Timeout = TimeSpan.FromMinutes(10) },
    DevOverrides.Verifier(),
    sp.GetRequiredService<UpdateStateStore>(),
    sp.GetRequiredService<VersionLayout>(),
    sp.GetRequiredService<UpdaterPaths>(),
    manifestUrls: DevOverrides.ManifestUrls()));
var settingsPath = DevOverrides.SettingsPath(Path.Combine(ConfigPathResolver.GetProgramDataDir(), "updatersettings.json"), stateDir);
builder.Services.AddSingleton(sp => new UpdateAlerter(
    sp.GetRequiredService<UpdaterPaths>(),
    new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
    install.MachineId,
    () => UpdaterSettings.Load(settingsPath).AlertWebhookUrl));
builder.Services.AddHostedService<ControlPipeService>();
builder.Services.AddHostedService(sp => new UpdaterWorker(
    sp.GetRequiredService<UpdaterEngine>(),
    sp.GetRequiredService<ApplyOrchestrator>(),
    sp.GetRequiredService<UpdateStateStore>(),
    sp.GetRequiredService<VersionLayout>(),
    sp.GetRequiredService<UpdaterControlState>(),
    sp.GetRequiredService<UpdaterStatusHolder>(),
    install,
    sp.GetRequiredService<IInstallRegistry>(),
    sp.GetRequiredService<UpdateAlerter>(),
    settingsPath,
    sp.GetRequiredService<ILogger<UpdaterWorker>>()));

using var host = builder.Build();
await host.RunAsync();
