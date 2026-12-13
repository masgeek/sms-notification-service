using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using FeeSyncer.Shared;

namespace FeeSyncer.Tray;

/// <summary>
/// The Updater unpacks newer Tray builds next to the services. When one appears and nothing is open, the Tray hands over
/// to the launcher and exits; the launcher starts the new build and falls back to this one if it cannot start.
/// </summary>
internal sealed class TrayUpdateWatcher : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(2);

    private readonly DispatcherTimer _timer;
    private readonly Version _own;

    public TrayUpdateWatcher()
    {
        _own = Version.TryParse(VersionHelper.GetCurrentVersion(), out var version) ? TrayComponent.Normalize(version) : new Version(0, 0, 0);
        _timer = new DispatcherTimer { Interval = FirstCheck };
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = CheckInterval;
            Check();
        };
        _timer.Start();
    }

    private void Check()
    {
        try
        {
            var root = TrayComponent.FindAppRoot(AppContext.BaseDirectory);
            if (root is null)
                return;

            var best = TrayComponent.Plan(TrayComponent.Discover(root), new TrayBadList(TrayBadList.DefaultPath()).Load()).FirstOrDefault();
            if (best is null || best.Version <= _own)
                return;

            // Never close a window the user is working in; try again at the next interval.
            if (Application.Current.Windows.OfType<Window>().Any(window => window.IsVisible))
                return;

            AppLogger.Info("Tray", $"Tray {best.Version} is installed; restarting from {_own}.");
            Process.Start(new ProcessStartInfo(TrayComponent.LauncherPath(root), $"--wait-pid {Environment.ProcessId}")
            {
                UseShellExecute = false,
            });
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Tray", $"Tray update check failed: {ex.Message}");
        }
    }

    public void Dispose() => _timer.Stop();
}
