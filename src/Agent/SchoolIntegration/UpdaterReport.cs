using System.Text.Json.Serialization;
using FeeSyncer.Shared;

namespace FeeSyncer.Agent.SchoolIntegration;

/// <summary>
/// Auto-updater status sent with the heartbeat, over the Agent's existing authenticated gateway connection.
/// It carries versions and coarse state only: no paths, tokens or configuration.
/// </summary>
internal sealed record UpdaterReport(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("installed_version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstalledVersion = null,
    [property: JsonPropertyName("pending_version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PendingVersion = null,
    [property: JsonPropertyName("updater_version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpdaterVersion = null,
    [property: JsonPropertyName("last_result"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastResult = null,
    [property: JsonPropertyName("reported_at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReportedAt = null,
    [property: JsonPropertyName("last_alert"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpdaterAlertReport? LastAlert = null);

internal sealed record UpdaterAlertReport(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("at")] DateTimeOffset? At);

internal interface IUpdaterStatusSource
{
    Task<UpdaterStatus?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>Reads the Updater's status over its local named pipe; reading needs no administrator rights.</summary>
internal sealed class PipeUpdaterStatusSource : IUpdaterStatusSource
{
    public async Task<UpdaterStatus?> GetAsync(CancellationToken cancellationToken) =>
        (await UpdaterControlClient.SendAsync("STATUS", TimeSpan.FromSeconds(2), cancellationToken: cancellationToken))?.Status;
}

internal static class UpdaterReportBuilder
{
    public const int MaxResultLength = 200;

    /// <summary>A machine without a running Updater reports "unavailable" so the fleet view can tell it from "up to date".</summary>
    public static UpdaterReport Build(UpdaterStatus? status)
    {
        if (status is null)
            return new UpdaterReport("unavailable");

        var alert = string.IsNullOrWhiteSpace(status.LastAlertKind)
            ? null
            : new UpdaterAlertReport(status.LastAlertKind, status.LastAlertVersion, status.LastAlertAt);

        return new UpdaterReport(
            status.State,
            status.InstalledVersion,
            string.IsNullOrEmpty(status.PendingVersion) ? null : status.PendingVersion,
            status.UpdaterVersion,
            Truncate(status.LastResult),
            status.UpdatedAt,
            alert);
    }

    private static string? Truncate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        return trimmed.Length <= MaxResultLength ? trimmed : trimmed[..MaxResultLength];
    }
}
