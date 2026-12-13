using System.Windows;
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

    private async Task SendAsync(string command)
    {
        MessageText.Text = string.Empty;
        var reply = await UpdaterControlClient.SendAsync(command, Timeout);
        if (reply is null)
            MessageText.Text = "The update service did not answer. Is FeeSyncer Updater installed and running?";
        else if (!reply.Ok)
            MessageText.Text = reply.Message + " Run the Tray app as an administrator to control updates.";

        await RefreshAsync();
    }

    private async void Check_Click(object sender, RoutedEventArgs e) => await SendAsync("CHECK");

    private async void UpdateNow_Click(object sender, RoutedEventArgs e) => await SendAsync("UPDATE_NOW");

    private async void Snooze1_Click(object sender, RoutedEventArgs e) => await SendAsync("SNOOZE 60");

    private async void Snooze24_Click(object sender, RoutedEventArgs e) => await SendAsync("SNOOZE 1440");

    private async void Resume_Click(object sender, RoutedEventArgs e) => await SendAsync("SNOOZE 0");
}
