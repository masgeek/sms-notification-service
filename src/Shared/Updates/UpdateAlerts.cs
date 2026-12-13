using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace FeeSyncer.Shared;

public sealed record UpdateAlert(string Kind, string Version, string Message, DateTimeOffset At, string Machine);

/// <summary>
/// Records update problems (rollback, quarantine, repeated check failures) in <c>alerts.jsonl</c> and, when an https
/// webhook is configured, POSTs them as JSON. It never throws: an alert must not break the update loop.
/// </summary>
public sealed class UpdateAlerter
{
    private const int MaxFileLines = 200;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan WebhookTimeout = TimeSpan.FromSeconds(10);

    private readonly UpdaterPaths _paths;
    private readonly HttpClient _http;
    private readonly string _machine;
    private readonly Func<string?> _webhookUrl;
    private readonly Func<DateTimeOffset> _now;

    public UpdateAlerter(UpdaterPaths paths, HttpClient http, string machine, Func<string?> webhookUrl, Func<DateTimeOffset>? now = null)
    {
        _paths = paths;
        _http = http;
        _machine = machine;
        _webhookUrl = webhookUrl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<UpdateAlert> RaiseAsync(string kind, string version, string message, CancellationToken ct)
    {
        var alert = new UpdateAlert(kind, version, message, _now(), _machine);
        AppLogger.Warn("Updater", $"[Alert] {kind} {version}: {message}");

        try { Append(alert); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn("Updater", $"Could not write alerts file: {ex.Message}");
        }

        await PostAsync(alert, ct).ConfigureAwait(false);
        return alert;
    }

    public IReadOnlyList<UpdateAlert> Recent(int count)
    {
        try
        {
            if (!File.Exists(_paths.AlertsFile))
                return [];

            return [.. File.ReadAllLines(_paths.AlertsFile)
                .TakeLast(count)
                .Select(line => JsonSerializer.Deserialize<UpdateAlert>(line, Options))
                .OfType<UpdateAlert>()];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private void Append(UpdateAlert alert)
    {
        Directory.CreateDirectory(_paths.StateDir);
        var lines = File.Exists(_paths.AlertsFile) ? File.ReadAllLines(_paths.AlertsFile).ToList() : [];
        lines.Add(JsonSerializer.Serialize(alert, Options));
        if (lines.Count > MaxFileLines)
            lines = lines.TakeLast(MaxFileLines).ToList();

        var temp = _paths.AlertsFile + ".tmp";
        File.WriteAllLines(temp, lines);
        File.Move(temp, _paths.AlertsFile, overwrite: true);
    }

    private async Task PostAsync(UpdateAlert alert, CancellationToken ct)
    {
        var url = _webhookUrl();
        if (string.IsNullOrWhiteSpace(url))
            return;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            AppLogger.Warn("Updater", "AlertWebhookUrl is ignored: it must be an https URL.");
            return;
        }

        try
        {
            // "text" makes the payload accepted by Slack-style incoming webhooks as well as generic receivers.
            var body = JsonSerializer.Serialize(new
            {
                text = $"[FeeSyncer {alert.Machine}] {alert.Kind} {alert.Version}: {alert.Message}",
                machine = alert.Machine,
                kind = alert.Kind,
                version = alert.Version,
                message = alert.Message,
                at = alert.At,
            }, Options);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(WebhookTimeout);
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(uri, content, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                AppLogger.Warn("Updater", $"Alert webhook answered {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            AppLogger.Warn("Updater", $"Alert webhook failed: {ex.Message}");
        }
    }
}
