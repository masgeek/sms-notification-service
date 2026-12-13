using System.Diagnostics;
using System.Runtime.InteropServices;
using FeeSyncer.Shared;

namespace FeeSyncer.TrayLauncher;

internal static class Program
{
    // A Tray that is still alive after this long started properly; one that dies sooner is treated as broken.
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(20);

    private static int Main(string[] args)
    {
        var log = OpenLog();
        try
        {
            // "--wait-pid N": a Tray that is restarting itself into a newer build asks us to wait for it to exit first.
            var passThrough = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid))
                {
                    WaitForExit(pid);
                    i++;
                }
                else
                {
                    passThrough.Add(args[i]);
                }
            }

            var appRoot = TrayComponent.FindAppRoot(AppContext.BaseDirectory);
            if (appRoot is null)
            {
                log("The FeeSyncer install folder was not found next to the launcher.");
                Fail("FeeSyncer could not be found. Reinstall FeeSyncer.");
                return 2;
            }

            var bad = new TrayBadList(TrayBadList.DefaultPath());
            var plan = TrayComponent.Plan(TrayComponent.Discover(appRoot), bad.Load());
            if (plan.Count == 0)
            {
                log("No Tray build is installed.");
                Fail("The FeeSyncer Tray is not installed. Reinstall FeeSyncer.");
                return 3;
            }

            log($"Candidates: {string.Join(", ", plan.Select(c => $"{c.Version}{(c.Bundled ? " (bundled)" : string.Empty)}"))}");

            var supervisor = new TrayLaunchSupervisor(
                candidate => new RealTray(Process.Start(new ProcessStartInfo(candidate.ExePath, passThrough)
                {
                    WorkingDirectory = candidate.Directory,
                    UseShellExecute = false,
                }) ?? throw new InvalidOperationException("The process did not start.")),
                bad.Add,
                log);

            var outcome = supervisor.Run(plan, StartupGrace);
            if (outcome == TrayLaunchOutcome.AllFailed)
            {
                Fail("The FeeSyncer Tray could not start. The services keep running. See %LOCALAPPDATA%\\FeeSyncer\\logs\\tray-launcher.log, or reinstall FeeSyncer.");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            log($"Launcher failed: {ex}");
            return 1;
        }
    }

    private static void WaitForExit(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
    }

    private static Action<string> OpenLog()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FeeSyncer", "logs", "tray-launcher.log");
        return message =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                    File.Delete(path);

                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never stop the Tray from starting.
            }
        };
    }

    private static void Fail(string message) => MessageBoxW(IntPtr.Zero, message, "FeeSyncer Tray", 0x10);

    private sealed class RealTray(Process process) : ITrayProcess
    {
        public bool WaitForExit(TimeSpan timeout) => process.WaitForExit(timeout);

        public int ExitCode => process.ExitCode;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
