# School Integration Agent

`FeeSyncer.Agent` is a standalone .NET 10 worker and Windows service. It handles
student and fee snapshots, approved payment write-back, heartbeats, MQTT wake
hints, and optional scheduled Fee Processor deployments. It does not run inside
`FeeSyncer.Sms`.

## Enrollment

Enrollment bootstraps a permanent school-scoped token:

1. Generate a single-use `enroll_...` code for the target school in the central admin interface.
2. Open the FeeSyncer tray application and select **Settings > School Agent**.
3. Enter the code and an agent name, then select **Enroll / Re-enroll**.
4. The tray posts `enrollment_code` and `agent_name` to `/api/agent/enroll`.
5. The tray saves the returned `fsk_...` token and restarts `FeeSyncer.Agent`.

The code expires after 15 minutes and is never used after exchange. The Agent
executable has no enrollment client; the tray performs the exchange. The
installer does not accept enrollment credentials.

## Security

The Agent token, local API credentials, MQTT credentials, and updater credentials
are currently stored as plain JSON in the machine configuration. Restrict access
to `C:\ProgramData\Munywele\FeeSyncer`, do not place secrets in source control or
logs, and rotate any exposed credential. MQTT payloads contain notification
metadata only, not student, fee, payment, lease-token, or job data.

The tray requires an enrollment response token beginning with `fsk_`. Agent
startup currently validates only that the configured token has at least 32
characters, so operators must still ensure the correct token type is used.

## Configuration

Production overrides are read from:

```text
C:\ProgramData\Munywele\FeeSyncer\appsettings.json       (shared machine settings)
C:\ProgramData\Munywele\FeeSyncer\agentsettings.json     (Agent machine settings)
```

The Agent loads packaged defaults, environment-specific defaults, the shared
machine settings, and then `agentsettings.json`. Environment variables and
command-line arguments remain explicit final overrides. Both Windows service and
interactive console runs therefore use the same ProgramData settings regardless
of working directory or Debug/Release build.

Machine settings are split by target: the shared `appsettings.json` holds the
gateway `FeeSyncer` block (base URL and API endpoint paths), `SmsService`,
`Logging`, and `Tray`. `agentsettings.json` holds only the `Agent` block, so the
enrolled token and gateway URL cannot drift into conflicting locations.

Example `agentsettings.json`:

```json
{
  "Agent": {
    "Enabled": true,
    "AgentToken": "fsk_...",
    "LocalApiBaseUrl": "http://127.0.0.1:8001/api/",
    "LocalApiPassword": "...",
    "LocalApiUsername": "...",
    "RequestTimeoutSeconds": 30,
    "IdleDelaySeconds": 5,
    "WorkPollSeconds": 30,
    "LongPollSeconds": 10,
    "HeartbeatSeconds": 60,
    "LeaseRenewalSeconds": 30,
    "MqttEnabled": true,
    "MqttBrokerHost": "wss://mqtt.munywele.co.ke/mqtt",
    "MqttBrokerPort": 443,
    "MqttBrokerPath": "/mqtt",
    "MqttUseTls": true,
    "MqttUsername": "",
    "MqttPassword": "",
    "MqttTopicPrefix": "fee-syncer/agent",
    "MqttClientId": "",
    "MqttSessionExpirySeconds": 86400,
    "MqttHealthSeconds": 60,
    "MqttKeepAliveSeconds": 30,
    "MqttReconnectMinSeconds": 1,
    "MqttReconnectMaxSeconds": 60
  }
}
```

`FeeSyncer:BaseUrl` is the effective central URL when present. Central URLs must
use HTTPS unless they are loopback. The local API must use HTTP or HTTPS on a
loopback address. Timing values are range-validated at startup.

## MQTT

Production uses MQTT over secure WebSockets, normally:

```text
wss://mqtt.munywele.co.ke/mqtt
```

The subscription topic is derived from the configured prefix and a SHA-256 hash
of the Agent token:

```text
fee-syncer/agent/key/<token-hash>/work
```

If `MqttUsername` is empty, the Agent token is used as the MQTT username. The
configured password is sent as the MQTT password. Because of that, the Agent
refuses to connect to an unencrypted `ws://` broker that is not a loopback
address while `MqttUsername` is empty; use `wss://` or set `MqttUsername`.

Accepted notifications must be version 1 `work_available` messages with a valid
event ID, job ID, operation, and timestamp. Duplicate, stale, future-dated,
wrong-topic, malformed, and oversized notifications are ignored.

On connection or notification, MQTT wakes the HTTP lease loop immediately. HTTP
polling continues on the server-advertised cadence while MQTT is disconnected or
disabled (`Agent:MqttEnabled=false` is a supported HTTP-only mode). MQTT never
provides executable work and never gates work discovery.

The Agent uses MQTT 5 with a stable client ID, clean start disabled, and a
bounded persistent session. If `MqttClientId` is blank, a nonsecret identifier is
derived from the enrolled token hash. The connection publishes:

```text
fee-syncer/agent/key/<token-hash>/events
fee-syncer/agent/key/<token-hash>/presence
```

Presence is retained at QoS 1 with an offline last will. Events include hello,
HTTP-heartbeat acknowledgement, health, and coarse work progress. They never
include records, job IDs, lease values, page hashes, local paths, or credentials.

### WSS Troubleshooting

The WebSocket handshake must return HTTP `101 Switching Protocols`. HTTP `200`
usually means `/mqtt` reached a normal HTTP handler or the EMQX dashboard. Route
`/mqtt` to the EMQX WebSocket listener, commonly port 8083 behind the TLS proxy,
before dashboard fallback routes.

## Gateway Operations

All runtime gateway calls use `Authorization: Bearer <AgentToken>`.

| Purpose | Method | Default route |
|---|---|---|
| Lease work | GET | `api/agent/work?wait=10` |
| Heartbeat | POST | `api/agent/heartbeat` |
| Renew lease | POST | `api/agent/sync-jobs/{jobId}/renew` |
| Upload page | PUT | `api/agent/sync-jobs/{jobId}/pages/{page}` |
| Complete snapshot | POST | `api/agent/sync-jobs/{jobId}/complete` |
| Complete payment | POST | `api/agent/payment-jobs/{jobId}/complete` |
| Report failure | POST | `api/agent/sync-jobs/{jobId}/fail` |

Supported operations are:

- `students.snapshot.v1`
- `fees.snapshot.v1`
- `payments.record.v1`

Snapshot pages are serialized once as unescaped UTF-8 JSON and hashed with
SHA-256 over those exact bytes. Upload, renewal, completion, payment completion,
and failure calls send both the lease token and generation. Snapshot completion
normally returns `202 uploaded`; this means server materialization was accepted,
not that tenant activation has completed. Heartbeats advertise all three
capabilities and provide the polling cadence and maximum long-poll duration.

### Updater status in the heartbeat

The heartbeat body can also carry an optional `updater` object, read from the local FeeSyncer Updater over its status pipe, so the gateway sees which version each school runs and whether updates are healthy. It uses the Agent's existing bearer token and cadence; no new endpoint or credential is involved.

```json
"updater": {
  "state": "idle | waiting | applying | disabled | unavailable",
  "installed_version": "5.0.1",
  "pending_version": "5.0.2",
  "updater_version": "5.0.1",
  "last_result": "5.0.2 is staged.",
  "reported_at": "2026-06-10T12:00:00Z",
  "last_alert": { "kind": "rollback | quarantined | check-failing", "version": "5.0.0", "at": "2026-06-10T11:40:00Z" }
}
```

- `unavailable` means no Updater answered on the machine; `pending_version` and `last_alert` are omitted when empty; `last_result` is cut at 200 characters.
- The gateway must accept (or ignore) the extra field. If it answers a heartbeat that carries `updater` with a 4xx validation error, the Agent retries the same heartbeat without it and stops sending the block until it restarts, so this telemetry can never stop work leasing. The log shows one `[Heartbeat]` warning.
- Set `Agent:ReportUpdaterStatus` to `false` to turn it off. Capabilities are not changed.

Individual page payloads contain only `content_hash` and `records`. The Agent
reports `expected_record_count` through the progress endpoint and sends the final
`record_count` in the completion manifest. Structured gateway validation errors
retain their code, message, and field-level reasons in Agent logs instead of
being collapsed into a generic invalid-payload message.

Gateways should return validation failures as HTTP 422 with a stable `code`, a
human-readable `message`, and an `errors` object keyed by record and field path.
The Agent logs those details without logging the submitted record payload.

### Failure handling

The work loop keeps running through gateway errors rather than stopping:

| Condition | Behavior |
|---|---|
| HTTP 401 (non-lease call) or 403 | Logged as critical; wait 5 minutes, then poll again. Re-enroll if it persists |
| HTTP 404 or 405 on a non-lease call | Treated as an incompatible protocol configuration; wait 5 minutes, then poll again |
| HTTP 429 | Wait for `Retry-After` (30 seconds if absent), capped at 1 hour |
| 401, 409, 428 or 404 on a lease-mutating call | Lease lost: discard the job and poll for authoritative work |
| Other 4xx | Failure is reported to the gateway for that job |
| Timeouts, transport errors, 5xx | Exponential backoff from 1 second up to 60 seconds with +/-20% jitter |

Lease renewal tolerates up to two consecutive timeouts or transport/5xx errors;
a third, a lost lease, or an authentication error stops the job. Shutdown
requests during any of these waits end the worker cleanly.

## Local API

The default base URL is `http://127.0.0.1:8001/api/`. The Agent uses:

| Purpose | Route |
|---|---|
| Login | `POST v1/users/login` |
| Students | `GET v1/students?page=N&per_page=P` |
| Fee balances | `GET v1/fees?page=N&per_page=P` |
| Record payment | `POST v1/payments` |

Local access tokens are cached in memory and refreshed before expiry. HTTP 422
with the known duplicate M-Pesa-code response is reported as `duplicate`; other
validation failures are rejected.

The current student serializer emits the approved adapter record fields defined
in `Contracts.cs`. The checked-in JSON schema under `tests/contracts` should be
kept synchronized whenever that contract changes.

## Fee Processor Updates

When enabled (`Agent:FeeProcessorUpdateEnabled`), `FeeProcessorUpdateWorker`
runs independently of gateway jobs; intervals longer than 30 days are waited
out in chunks. It can back up `.env` and the previous Git commit, stop configured Windows services,
update a configured Git branch or tag, run `pnpm install`, `pnpm build`, Composer,
and Laravel migration/cache commands, and restart the configured services.
Missing pnpm or a failed pnpm install/build is logged but does not stop the
remaining deployment steps. Configure and test this feature from the tray before
enabling its schedule.

Detailed deployment output is written separately to
`C:\ProgramData\Munywele\FeeSyncer\logs\fee-processor-updates.log`. Scheduled
updates, including configuration failures and exceptions, do not write to the
Agent console or Agent HTTP log category.

## Diagnostics

The Agent publishes a read-only busy status on the local named pipe
`FeeSyncer.Status.FeeSyncer.Agent` (reasons `sync-job`, `payment`,
`fee-processor-deploy`) so the `FeeSyncer.Updater` service does not restart it
mid-job. The SMS service publishes `sms-batch` on `FeeSyncer.Status.FeeSyncer.Sms`.

The Agent defines process-local .NET metrics for MQTT connections,
notifications, work checks, and lease latency. No exporter is configured by
default. Operational logs are written under:

```text
C:\ProgramData\Munywele\FeeSyncer\logs\
```

When the `FeeSyncer.Agent.SchoolIntegration.AgentHttpLoggingHandler` category is
set to `Debug`, both gateway and local-school HTTP clients log every request and
response with method, URL, status, duration, correlation ID, and header/body
metadata. Authorization, lease, cookie, password, token, and payload values are
never logged. Windows Event Log deployments must also allow `Debug` for the
`Logging:EventLog:LogLevel` provider.

Student page uploads also log up to three redacted sample records at `Debug`.
Class, enrollment, term, and other non-identifying structural fields remain
visible, while admission/source IDs, names, phone numbers, parent names, and
balances are replaced with `[redacted]`.

The global level can be set under **Settings > Logging**.
Saving writes the selected `Logging:LogLevel:Default` and
`Logging:EventLog:LogLevel:Default` values to both SMS and Agent machine
configuration files. Restart the services when prompted to apply the new level.

The Agent writes `Agent`-prefixed daily log files to
`C:\ProgramData\Munywele\FeeSyncer\logs`. Host startup records whether it is
running as a native Windows service, an interactive console, or through a
service wrapper, and reports when `Agent:Enabled=false` prevents worker
registration. The processing worker runs in all hosting modes when enabled.
Serilog writes color-coded, human-readable console events. ANSI colors are
disabled automatically when output is redirected or captured by a service.
Console source contexts are shortened to the emitting class name, for example:
`[2026-08-26 07:39:04] [INFO] [MqttAgentConnection] MQTT connection attempt.`
File events use newline-delimited Compact Log Event Format (CLEF) JSON and
include the timestamp, message template, level, exception, source context,
application, environment, and structured message properties. The Agent files
follow the `Agent-yyyyMMdd.json` naming convention; SMS uses `Sms-yyyyMMdd.json`.
Daily and size-based rolling and time-based retention are controlled by each
service's logging settings. JSON files contain no ANSI control codes and can be
ingested directly by Serilog-compatible log processors.

When `Debug` is selected, failed tray local API tests display and log the HTTP
status, safe response headers, and up to 64 KiB of the response body. Configured
local API credentials and sensitive response headers remain redacted.
