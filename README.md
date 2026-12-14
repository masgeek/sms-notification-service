# FeeSyncer

FeeSyncer is a .NET 10 Windows application suite for SMS notification delivery
and school-system synchronization.

## Components

| Project | Purpose |
|---|---|
| `FeeSyncer.Sms` | Watches SQL Server for pending notifications and sends them to the central HTTP API |
| `FeeSyncer.Agent` | Synchronizes students and fees, records approved payments, and can update the local fee processor |
| `FeeSyncer.Tray` | Manages both Windows services, configuration, enrollment, logs, and diagnostics |
| `FeeSyncer.Console` | Console-based service monitor |
| `FeeSyncer.Updater` | Separately installed Windows service that stages and applies signed updates (see [Silent Auto-Updater](docs/silent-auto-updater.md)) |
| `FeeSyncer.Shared` | Shared configuration, service-control, validation, update, and deployment support |

The SMS and school-agent workloads run as separate processes. A failure in one
does not stop the other.

## Architecture

### SMS delivery

```text
SQL Server sms_notifications
  -> SqlDependency (Service Broker) or retry timer
  -> NotificationProcessor
  -> HTTP POST /api/v1/notifications
```

`TableChangeListener` performs startup catch-up and receives one-shot
`SqlDependency` notifications; a 30-second sweep re-registers a dormant
subscription. `RetryPoller` checks time-eligible retries.
`NotificationProcessor` serializes in-process batches with `SemaphoreSlim` and
processes at most 100 eligible rows per query.

### School integration

```text
MQTT work hint
  -> HTTP lease from the central gateway
  -> loopback school API
  -> resumable HTTP page uploads or payment completion
```

MQTT carries metadata-only wake hints. HTTP remains authoritative for leases,
records, completion, and failure reporting. The Agent polls HTTP periodically
whether MQTT is connected or not; MQTT only accelerates the next work check.
The same persistent MQTT connection publishes retained presence and bounded
operational events back to the central service.

## Requirements

- Windows x64
- SQL Server with Service Broker enabled
- .NET 10 SDK for development
- .NET 10 Runtime and Desktop Runtime for framework-dependent installation
- Access to `https://fees.munywele.co.ke/`
- A local school API at a loopback address for school integration

Enable Service Broker on the SMS database:

```sql
ALTER DATABASE school SET ENABLE_BROKER;
```

## Database Schema

The SMS service expects this SQL Server shape:

```sql
CREATE TABLE dbo.sms_notifications (
    id               BIGINT IDENTITY(1,1) PRIMARY KEY,
    phone_number     NVARCHAR(50) NOT NULL,
    mpesa_code       NVARCHAR(100) NOT NULL,
    adm_no           NVARCHAR(50) NOT NULL,
    stud_names       NVARCHAR(200) NULL,
    amount           DECIMAL(18,2) NULL,
    receipt_no       NVARCHAR(100) NULL,
    dated            DATETIME NULL,
    description_json NVARCHAR(MAX) NULL,
    status           NVARCHAR(20) NOT NULL DEFAULT 'PENDING',
    max_retries      INT NOT NULL DEFAULT 5,
    retry_count      INT NOT NULL DEFAULT 0,
    retry_after      DATETIME NULL,
    created_at       DATETIMEOFFSET NULL,
    updated_at       DATETIMEOFFSET NULL
);
```

The active statuses are `PENDING`, `PROCESSED`, and `CANCELLED`. `FAILED` is
reserved. HTTP 401, 403, 408, 429 and 5xx responses and transport errors are
retryable: they are rescheduled with exponential backoff and random +/-20
percent jitter, and cancelled once `max_retries` is reached. Other 4xx
responses are cancelled immediately.

## Configuration

Installed configuration is machine-wide:

| Component | Production file |
|---|---|
| SMS and tray | `C:\ProgramData\Munywele\FeeSyncer\appsettings.json` |
| Agent | `C:\ProgramData\Munywele\FeeSyncer\agentsettings.json` |
| Logs | `C:\ProgramData\Munywele\FeeSyncer\logs\` |

The SMS service in a Release build loads packaged `appsettings.json`,
environment-specific JSON, environment variables, command-line arguments, and
then the ProgramData file; the ProgramData values win. Debug builds skip the
machine file and use development configuration instead. This Debug/Release
choice is compile-time; it is not controlled solely by `DOTNET_ENVIRONMENT`.

The Agent loads packaged defaults, environment-specific JSON, the shared
machine `appsettings.json`, and `agentsettings.json` in every build, and then
applies environment variables and command-line arguments last.

Use the tray application's **Settings** screen for normal configuration. The
files contain credentials as plain JSON, so restrict access to ProgramData and
never commit production values.

### SMS settings

```json
{
  "FeeSyncer": {
    "BaseUrl": "https://fees.munywele.co.ke/",
    "ApiEndpoints": {
      "SmsNotifications": "api/v1/notifications"
    }
  },
  "SmsService": {
    "ConnectionString": "Server=127.0.0.1;Database=school;User Id=sa;Password=...;TrustServerCertificate=True;",
    "AuthorizationToken": "...",
    "RetryBackoffSeconds": 30,
    "RetryPollIntervalSeconds": 30
  }
}
```

Log rotation, retention and the total log-folder size cap are shared by all
services and set in `logsettings.json`; see [docs/deployment.md](docs/deployment.md#logging).

`SmsService:SmsApiUrl` is derived from `FeeSyncer:BaseUrl` and the configured
SMS endpoint when a base URL is present.

### Agent settings

```json
{
  "Agent": {
    "Enabled": true,
    "AgentToken": "fsk_...",
    "LocalApiBaseUrl": "http://127.0.0.1:8001/api/",
    "LocalApiUsername": "...",
    "LocalApiPassword": "...",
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

See [School Integration Agent](docs/school-integration.md) for enrollment,
gateway operations, local API requirements, and MQTT details.

## Enrollment

1. Generate a single-use `enroll_...` code for the school in the central admin interface.
2. Open **Settings > School Agent** in the tray application.
3. Enter the enrollment code, agent name, and local API credentials.
4. Select **Enroll / Re-enroll**.

The tray exchanges the code at `POST /api/agent/enroll`, stores the returned
`fsk_...` token in `agentsettings.json`, and restarts the Agent service. The
installer does not handle enrollment. Enrollment codes expire after 15 minutes
and are not runtime credentials.

## Development

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/Sms/FeeSyncer.Sms.csproj
dotnet run --project src/Agent/FeeSyncer.Agent.csproj
dotnet run --project src/Tray/FeeSyncer.Tray.csproj
```

The repository currently contains 223 xUnit tests:

| Test project | Count |
|---|---:|
| SMS | 23 |
| Agent | 36 |
| Tray (also covers the shared update and updater code) | 164 |

Tests do not require a live SQL Server, SMS provider, MQTT broker, or school API.

## Build and Install

```powershell
./publish.ps1
./publish-framework.ps1
```

The scripts publish SMS, Agent, Tray, Console, and Updater applications. Build
the Inno Setup installers with:

```powershell
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer.iss
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer-framework.iss
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\updater.iss
```

The FeeSyncer installers place each release under
`C:\Program Files\FeeSyncer\versions\<version>` and point the
`C:\Program Files\FeeSyncer\current` junction at it. Both Windows services are
registered against `current\...` with delayed-auto startup and are left
stopped after a fresh install; the installer can launch the tray with
`--setup`. Configure and start services from the Control Panel after
installation. The separate `FeeSyncer-Updater-Setup-<version>.exe` installs the
optional `FeeSyncer.Updater` service.

See [Deployment Guide](docs/deployment.md) for layouts, service commands,
upgrades, logging, and troubleshooting.

## Tray Application

The tray application provides:

- A combined Control Panel for `FeeSyncer.Sms` and `FeeSyncer.Agent`
- Start, stop, restart, install, and uninstall controls
- SMS and agent configuration
- Agent enrollment and MQTT diagnostics
- Fee Processor update configuration and manual update execution
- Log viewing and manual SMS insertion
- Connection validation and release checks against the signed update manifest
- Hash-verified installer download and elevated self-update with service-state restoration
- An **Automatic Updates** window (status, check now, update now, snooze) that talks to the `FeeSyncer.Updater` service when it is installed
- An About dialog available from the Control Panel and tray menu

The current installer uses an all-users Startup-folder shortcut when tray
startup is selected.

## CI/CD

- `.github/workflows/ci.yml` (CI) runs on non-documentation pushes and manual dispatch.
- `release-pr.yml` (Release PR): a successful CI run on `develop` opens or updates a release PR to `main`, but only when shipped code (`src/`, `installer/`, publish scripts, solution/build files) changed since `main`.
- `release.yml` (Release): runs after a successful CI run on `main`, on a pushed `<major>.<minor>.<patch>` tag, or by manual dispatch (from `main`, or with the `tag` of an existing tag that is on `main`). It tags only when shipped code changed, builds on Windows, and publishes to a draft GitHub release, verifies the draft's assets, then publishes it. It signs `latest.json` with the `UPDATE_SIGNING_KEY` secret (environment `release-signing`) and finally publishes the S3 update channel. A failed run removes the draft release and the tag it created.
- `publish-s3.yml` (Publish S3): manual retry that downloads a release's installers and payloads and republishes them, with a freshly signed manifest, to S3.
- `renovate-refresh.yml` (Renovate Refresh): weekly rebase request for stale Renovate PRs.

A release contains four self-contained ZIPs (SMS, Agent, Tray, Console), the
self-contained, framework-dependent, and updater installers, two update payload
ZIPs, and the signed `latest.json` with `latest.json.sig`. The same installers,
payloads, `latest.json`, and signature are published to the public S3 channel;
S3 objects are uploaded in 8 MB parts to stay under Cloudflare's 100 MB body cap.

Public update metadata is available at
`https://s3.munywele.co.ke/fee-syncer/latest.json`, with its detached signature
at `latest.json.sig`. Versioned artifacts live under
`https://s3.munywele.co.ke/fee-syncer/<version>/`. S3 write credentials are
repository secrets and are never embedded in the application. If the S3
manifest is unavailable or invalid, clients fall back to the public GitHub
release `latest.json`. Clients verify the manifest signature against the public
key pinned in the code and require exact size and SHA-256 verification before
installation. See [Update Signing Key](docs/update-signing-key.md).

Versions are generated from conventional commits during release. The release
workflow updates `Directory.Build.props` only in its build workspace.

## Documentation

- [Deployment Guide](docs/deployment.md)
- [School Integration Agent](docs/school-integration.md)
- [Project Reference](docs/PROJECT_SUMMARY.md)
- [Tray Application](docs/tray-app-plan.md)
- [Silent Auto-Updater](docs/silent-auto-updater.md) (operations), [local test bench](docs/silent-auto-updater-dev.md), and [design plan](docs/silent-auto-updater-plan.md)
- [Update Signing Key](docs/update-signing-key.md)
- [Installer](installer/README.md)
- [Database Migration Notes](docs/database-migration.md)
