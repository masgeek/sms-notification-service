using System.Net;
using System.Text;
using System.Text.Json;
using FeeSyncer.Agent.SchoolIntegration;
using FeeSyncer.Shared;
using Microsoft.Extensions.Options;

namespace FeeSyncer.Agent.Tests;

public sealed class UpdaterHeartbeatTests
{
    private const string Accepted = """{"data":{"accepted":true,"work_poll_seconds":30,"long_poll_max_seconds":10,"require_lease_generation":true}}""";
    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static GatewayClient Gateway(List<string> bodies, Func<string, HttpResponseMessage> respond)
    {
        var client = new HttpClient(new StubHandler(async request =>
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            bodies.Add(body);
            return respond(body);
        }))
        { BaseAddress = new Uri("https://gateway.example.test/") };
        return new GatewayClient(client, Options.Create(new AgentOptions()));
    }

    private static AgentHeartbeat Heartbeat(UpdaterReport? updater) =>
        new("5.0.1", ["students.snapshot.v1"], ["adapter:1"], updater);

    private static UpdaterReport Report() =>
        new("waiting", "5.0.1", "5.0.2", "5.0.1", "5.0.2 is staged.", Now, new UpdaterAlertReport("rollback", "5.0.0", Now));

    [Fact]
    public async Task Heartbeat_carries_the_updater_block_with_stable_field_names()
    {
        var bodies = new List<string>();
        var gateway = Gateway(bodies, _ => Json(HttpStatusCode.OK, Accepted));

        await gateway.HeartbeatAsync(Heartbeat(Report()), CancellationToken.None);

        using var json = JsonDocument.Parse(Assert.Single(bodies));
        var updater = json.RootElement.GetProperty("updater");
        Assert.Equal("waiting", updater.GetProperty("state").GetString());
        Assert.Equal("5.0.1", updater.GetProperty("installed_version").GetString());
        Assert.Equal("5.0.2", updater.GetProperty("pending_version").GetString());
        Assert.Equal("5.0.1", updater.GetProperty("updater_version").GetString());
        Assert.Equal("rollback", updater.GetProperty("last_alert").GetProperty("kind").GetString());
        Assert.Equal("5.0.0", updater.GetProperty("last_alert").GetProperty("version").GetString());
        Assert.False(json.RootElement.TryGetProperty("capabilities", out var caps) && caps.GetArrayLength() != 1, "capabilities are unchanged");
    }

    [Fact]
    public async Task Heartbeat_without_updater_data_is_exactly_the_old_payload()
    {
        var bodies = new List<string>();
        var gateway = Gateway(bodies, _ => Json(HttpStatusCode.OK, Accepted));

        await gateway.HeartbeatAsync(Heartbeat(null), CancellationToken.None);

        using var json = JsonDocument.Parse(Assert.Single(bodies));
        Assert.False(json.RootElement.TryGetProperty("updater", out _));
    }

    [Fact]
    public async Task A_gateway_that_rejects_the_updater_block_still_gets_the_heartbeat_and_is_not_sent_it_again()
    {
        var bodies = new List<string>();
        var gateway = Gateway(bodies, body => body.Contains("\"updater\"", StringComparison.Ordinal)
            ? Json((HttpStatusCode)422, """{"error":{"code":"invalid_payload","message":"The updater field is not allowed."}}""")
            : Json(HttpStatusCode.OK, Accepted));

        var first = await gateway.HeartbeatAsync(Heartbeat(Report()), CancellationToken.None);
        var second = await gateway.HeartbeatAsync(Heartbeat(Report()), CancellationToken.None);

        Assert.True(first.Accepted);
        Assert.True(second.Accepted);
        Assert.Equal(3, bodies.Count);
        Assert.Contains("\"updater\"", bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"updater\"", bodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("\"updater\"", bodies[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rejected_heartbeat_without_the_updater_block_is_not_swallowed()
    {
        var gateway = Gateway([], _ => Json((HttpStatusCode)422, """{"error":{"code":"invalid_payload","message":"bad"}}"""));

        await Assert.ThrowsAsync<AgentRequestRejectedException>(() => gateway.HeartbeatAsync(Heartbeat(null), CancellationToken.None));
    }

    [Fact]
    public async Task A_rejected_credential_is_never_retried_as_a_telemetry_problem()
    {
        var bodies = new List<string>();
        var gateway = Gateway(bodies, _ => Json(HttpStatusCode.Unauthorized, "{}"));

        await Assert.ThrowsAsync<AgentAuthenticationException>(() => gateway.HeartbeatAsync(Heartbeat(Report()), CancellationToken.None));
        Assert.Single(bodies);
    }

    [Fact]
    public async Task A_server_error_is_not_treated_as_a_rejected_updater_block()
    {
        var bodies = new List<string>();
        var gateway = Gateway(bodies, _ => Json(HttpStatusCode.InternalServerError, "{}"));

        await Assert.ThrowsAsync<HttpRequestException>(() => gateway.HeartbeatAsync(Heartbeat(Report()), CancellationToken.None));
        Assert.Single(bodies);
    }

    [Fact]
    public void A_missing_updater_is_reported_as_unavailable()
    {
        var report = UpdaterReportBuilder.Build(null);

        Assert.Equal("unavailable", report.State);
        Assert.Null(report.InstalledVersion);
    }

    [Fact]
    public void Status_is_mapped_to_a_compact_report()
    {
        var status = new UpdaterStatus("waiting", "5.0.1", "5.0.2", "5.0.2 is staged.", Now, null, "notes", "text", "5.0.1", "quarantined", "5.0.0", Now);

        var report = UpdaterReportBuilder.Build(status);

        Assert.Equal("waiting", report.State);
        Assert.Equal("5.0.1", report.InstalledVersion);
        Assert.Equal("5.0.2", report.PendingVersion);
        Assert.Equal("5.0.1", report.UpdaterVersion);
        Assert.Equal("5.0.2 is staged.", report.LastResult);
        Assert.Equal(Now, report.ReportedAt);
        Assert.Equal(new UpdaterAlertReport("quarantined", "5.0.0", Now), report.LastAlert);
    }

    [Fact]
    public void An_empty_pending_version_and_no_alert_are_omitted()
    {
        var report = UpdaterReportBuilder.Build(new UpdaterStatus("idle", "5.0.1", "", null, Now));

        Assert.Null(report.PendingVersion);
        Assert.Null(report.LastAlert);
        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("pending_version", json, StringComparison.Ordinal);
        Assert.DoesNotContain("last_alert", json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_last_result_is_truncated_so_error_text_cannot_bloat_the_heartbeat()
    {
        var report = UpdaterReportBuilder.Build(new UpdaterStatus("idle", "5.0.1", null, new string('x', 5000), Now));

        Assert.Equal(UpdaterReportBuilder.MaxResultLength, report.LastResult!.Length);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
    }
}
