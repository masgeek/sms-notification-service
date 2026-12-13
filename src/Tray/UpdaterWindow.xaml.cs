using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FeeSyncer.Shared;

namespace FeeSyncer.Tray;

public partial class UpdaterWindow : Window
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private readonly DispatcherTimer _refreshTimer;

    public UpdaterWindow()
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            await RefreshAsync();
            _refreshTimer.Start();
        };
        Closed += (_, _) => _refreshTimer.Stop();
    }

    private async Task RefreshAsync()
    {
        var reply = await UpdaterControlClient.SendAsync("STATUS", Timeout);
        var status = reply?.Status;
        StateText.Text = UpdaterStatusText.State(status);
        InstalledText.Text = status?.InstalledVersion ?? "Unknown";
        PendingText.Text = UpdaterStatusText.Pending(status);
        SnoozeText.Text = UpdaterStatusText.Snooze(status, DateTimeOffset.UtcNow);
        ResultText.Text = status?.LastResult ?? string.Empty;

        var notes = UpdaterStatusText.Notes(status);
        NotesText.Text = notes;
        NotesPanel.Visibility = notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var alert = UpdaterStatusText.Alert(status);
        AlertText.Text = alert;
        AlertPanel.Visibility = alert.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CheckPatience = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ApplyPatience = TimeSpan.FromMinutes(5);

    private bool _busy;

    private void SetBusy(bool busy, string? message = null, Brush? color = null)
    {
        _busy = busy;
        foreach (var button in new[] { CheckButton, UpdateNowButton, Snooze1Button, Snooze24Button, ResumeButton })
            button.IsEnabled = !busy;

        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Cursor = busy ? Cursors.Wait : null;
        if (message is not null)
            Say(message, color);
    }

    private void Say(string message, Brush? color = null)
    {
        MessageText.Text = message;
        MessageText.Foreground = color ?? Brushes.Black;
    }

    // Sends one command and tells the user what happened: busy while it runs, then a success or an error line.
    // "Check now" and "Update now" only queue work for the service, so the window then follows its status until it finishes.
    private async Task SendAsync(string command, string verb, int snoozeMinutes = 0)
    {
        if (_busy)
            return;

        if (verb == "UPDATE_NOW")
        {
            var current = (await UpdaterControlClient.SendAsync("STATUS", Timeout))?.Status;
            if (string.IsNullOrEmpty(current?.PendingVersion))
            {
                Say("No update is waiting. Use Check now to look for one.", Brushes.DimGray);
                return;
            }
        }

        var sentAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        SetBusy(true, UpdaterStatusText.Working(verb));
        try
        {
            var reply = await UpdaterControlClient.SendAsync(command, Timeout);
            if (reply is null)
            {
                SetBusy(false, "The update service did not answer. Is FeeSyncer Updater installed and running?", Brushes.DarkRed);
                return;
            }

            if (!reply.Ok)
            {
                SetBusy(false, reply.Message + " Run the Tray app as an administrator to control updates.", Brushes.DarkRed);
                return;
            }

            switch (verb)
            {
                case "CHECK":
                    await FollowAsync(sentAt, status => status is { } s && s.UpdatedAt > sentAt, UpdaterStatusText.CheckFinished, CheckPatience);
                    break;
                case "UPDATE_NOW":
                    await FollowAsync(sentAt, status => UpdaterStatusText.UpdateProgress(status) is null && status?.UpdatedAt > sentAt, UpdaterStatusText.UpdateFinished, ApplyPatience);
                    break;
                default:
                    SetBusy(false, UpdaterStatusText.SnoozeConfirmed(snoozeMinutes), Brushes.DarkGreen);
                    break;
            }
        }
        finally
        {
            if (_busy)
                SetBusy(false);

            await RefreshAsync();
        }
    }

    private async Task FollowAsync(DateTimeOffset sentAt, Func<UpdaterStatus?, bool> finished, Func<UpdaterStatus?, string> outcome, TimeSpan patience)
    {
        var started = DateTimeOffset.UtcNow;
        while (IsLoaded && DateTimeOffset.UtcNow - started < patience)
        {
            await Task.Delay(PollEvery);
            var status = (await UpdaterControlClient.SendAsync("STATUS", Timeout))?.Status;
            if (finished(status))
            {
                var text = outcome(status);
                var failed = status?.LastAlertAt > sentAt;
                SetBusy(false, text, failed ? Brushes.DarkRed : Brushes.DarkGreen);
                return;
            }

            if (UpdaterStatusText.UpdateProgress(status) is { } progress)
                Say(progress);
        }

        SetBusy(false, "Still working. This window updates by itself; see Last result when it is done.", Brushes.DimGray);
    }

    private async void Check_Click(object sender, RoutedEventArgs e) => await SendAsync("CHECK", "CHECK");

    private async void UpdateNow_Click(object sender, RoutedEventArgs e) => await SendAsync("UPDATE_NOW", "UPDATE_NOW");

    private async void Snooze1_Click(object sender, RoutedEventArgs e) => await SendAsync("SNOOZE 60", "SNOOZE", 60);

    private async void Snooze24_Click(object sender, RoutedEventArgs e) => await SendAsync("SNOOZE 1440", "SNOOZE", 1440);

    private async void Resume_Click(object sender, RoutedEventArgs e) => await SendAsync("SNOOZE 0", "SNOOZE", 0);
}
