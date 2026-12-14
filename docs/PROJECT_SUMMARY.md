# FeeSyncer Project Reference

This document describes the implementation as of December 2026. Use source code
as the authority when behavior changes.

## Solution

`FeeSyncer.slnx` contains six product projects and three test projects:

```text
src/
|-- Sms/       SQL Server notification worker
|-- Agent/     School integration worker
|-- Updater/   Silent update service (separate installer)
|-- Shared/    Shared support library
|-- Tray/      WPF management application
`-- Console/   Console monitor
tests/
|-- Sms/
|-- Agent/
`-- Tray/
```

All product projects target .NET 10. Tray targets `net10.0-windows` and uses
WPF. The current repository version is defined in `Directory.Build.props`.

## SMS Service

Startup in `src/Sms/Program.cs`:

1. Handle `--version` and `-v`.
2. Rebuild configuration providers.
3. Derive `SmsService:SmsApiUrl` from `FeeSyncer:BaseUrl` and its endpoint.
4. Register file logging, Dapper mapping, services, and validation.
5. Probe the database with a 10-second startup timeout (a failure is logged as a warning and the listener retries on its own).
6. Run as `FeeSyncer.Sms` under Windows Service Control Manager when applicable.

Runtime registrations:

```text
INotificationRepository -> NotificationRepository
ISmsSender               -> SmsApiService
SqlDependencyListener
NotificationProcessor
TableChangeListener      -> hosted service
RetryPoller              -> hosted service
BusyStatusService        -> hosted service (status pipe for the Updater)
```

`TableChangeListener` performs startup catch-up and listens to
`dbo.sms_notifications`. `RetryPoller` waits for its first timer tick and then
checks retry eligibility. Both call a processor guarded by a zero-wait
`SemaphoreSlim`; overlapping in-process triggers are skipped.

The repository selects an unordered `TOP 100` eligible rows. Rows are processed
sequentially. There is no database claim state, so running multiple SMS service
instances can duplicate sends.

### HTTP and retries

`SmsApiService.SendAsync` performs one HTTP request. Success is any 2xx response.
HTTP 401, 403, 408, 429 and 5xx responses and transport exceptions are
retryable (an expired or rotated token is an operator fix, so 401/403 must not
cancel the notification). Other non-success responses are cancelled
immediately.

Retry delay is:

```text
RetryBackoffSeconds * 2^(retryCount - 1), with +/-20% jitter
```

`retry_count` represents scheduled retries, not every attempted request. A
retryable failure is cancelled instead of rescheduled once the next retry count
reaches `max_retries`. API error bodies are stored in `description_json`.

Marking a row `PROCESSED` after a successful send is retried up to three times,
because a lost status write would resend the SMS on the next poll. A failure on
one row is logged and the rest of the batch continues. `TableChangeListener`
also runs a 30-second sweep that re-registers a dormant `SqlDependency`
subscription; a `Subscribe`-type notification (for example Service Broker
disabled) is left to the sweep instead of re-registering immediately.

### SMS payload

```json
{
  "id": 4,
  "phone_number": "07130000000",
  "mpesa_code": "KA470213XK",
  "admission_no": "5551",
  "student_name": "Student Name",
  "amount": 2979.75,
  "receipt_no": "RCPT-1",
  "dated": "2026-07-02T18:54:26"
}
```

## Agent Service

`src/Agent/Program.cs` registers Windows Service lifetime as `FeeSyncer.Agent`.
When the Agent section binds with `Enabled=true`, registrations include:

```text
GatewayClient
SchoolApiClient
IStudentAdapter -> SchoolApiStudentAdapter
SchoolIntegrationWorker
FeeProcessorUpdateWorker
AgentBusyStatusService (status pipe for the Updater)
MqttAgentConnection (when MqttEnabled is true)
```

The work loop heartbeats, continuously requests HTTP leases, executes one
supported operation at a time, and renews the lease in parallel (up to two
consecutive renewal timeouts or 5xx responses are tolerated). MQTT signals only
accelerate the next HTTP check; polling continues during broker outages or when
MQTT is disabled.

The loop does not stop on gateway errors. Authentication (401/403) and protocol
(404/405 on non-lease calls) errors are logged as critical and retried after
five minutes; HTTP 429 waits for `Retry-After`, capped at one hour; other
transient failures back off exponentially (up to 60 seconds) with jitter. The
MQTT connection refuses an unencrypted `ws://` broker that is not loopback when
it would send the Agent token as the MQTT username.

The MQTT 5 connection is bidirectional and session-persistent. It subscribes to
work hints and publishes retained presence plus bounded operational events. All
durable work transitions remain on authenticated HTTP endpoints.

Supported operations:

- `students.snapshot.v1`
- `fees.snapshot.v1`
- `payments.record.v1`

Snapshot uploads are paged, SHA-256 hashed over their exact UTF-8 JSON bytes,
and resumable against confirmed page hashes. All lease mutations send the lease
token and generation. Payment completion uses a payment-specific completion
route.

The separate Fee Processor updater is locally scheduled. It is not a gateway
work operation and is not advertised as an Agent capability.

See [School Integration Agent](school-integration.md) for endpoints and options.

## Configuration

Production files:

```text
C:\ProgramData\Munywele\FeeSyncer\appsettings.json
C:\ProgramData\Munywele\FeeSyncer\agentsettings.json
```

Logs:

```text
C:\ProgramData\Munywele\FeeSyncer\logs\
```

Both service entry points clear the host defaults. The SMS service adds
packaged JSON, environment-specific JSON, environment variables, command-line
values, and, in Release builds only, the ProgramData `appsettings.json` last, so
its values override environment and command-line values. Debug SMS builds skip
the machine file. This distinction is compile-time. The Agent adds packaged
JSON, environment-specific JSON, the shared machine `appsettings.json`, the
machine `agentsettings.json`, then environment variables and command-line
values, in every build.

When `FeeSyncer:BaseUrl` is present, it overrides direct SMS/Agent URL values
through post-configuration. Endpoint paths also come from `FeeSyncer` settings.

Machine JSON currently stores secrets in plaintext. There is no DPAPI or
Credential Manager integration.

## Tray Application

`FeeSyncer.Tray` has no `Program.cs`; WPF generates its entry point from
`App.xaml`. Closing the Control Panel hides it. The tray **Exit** command shuts
down the process.

Key UI:

| File | Purpose |
|---|---|
| `TrayIcon.cs` | Icon, context menu, SMS background monitor, update notifications |
| `ControlPanel.xaml` | SMS and Agent service cards, Settings and Logs tabs |
| `ConfigEditor.xaml` | SMS, Agent, enrollment, MQTT, and Fee Processor settings |
| `StatusWindow.xaml` | Detailed SMS monitor status |
| `LogViewer.xaml` | Shared ProgramData log display and filtering |
| `SendNotificationDialog.xaml` | Direct SMS table insertion |
| `AboutWindow.xaml` | Version, components, and project links |
| `UpdateCheckWindow.xaml` | Manual update check, verified download, and elevated self-update |
| `UpdaterWindow.xaml` | Automatic Updates status and check/update-now/snooze requests to the Updater service |

The Control Panel prefers Servy for both services with delayed-auto startup and
falls back to native `sc.exe` installation. The Inno installer uses the same
Servy-first strategy with delayed-auto startup too, registered against the
`current` junction, but leaves the services stopped after a fresh install. The
tray menu also has an **Automatic Updates** window (`UpdaterWindow.xaml`) that
reads `Updates\status.json` and sends check, update-now and snooze requests to
the Updater over a named pipe.

The tray enrollment client validates `enroll_...`, posts to the central endpoint,
requires an `fsk_...` response token, saves it, and restarts the Agent.

The update checker polls the public S3 manifest at startup and then uses the
configurable `Tray:UpdateCheckInterval` schedule, which defaults to three hours.
Each manifest must carry a valid detached `latest.json.sig`, checked against the
key pinned in `UpdateSigningKeys.PinnedPublicKeys`; the GitHub release manifest
is the fallback. Manual checks are available from both the Control Panel and
tray menu and can download and launch the verified installer. The tray reports
a stopped SMS service once per transition to Stopped, not on every poll.

## Shared Library

`FeeSyncer.Shared` is referenced by SMS, Agent, Tray, and Console. It contains:

- Constants, paths, configuration readers, and URL composition
- Version and executable-path helpers
- Service monitoring and service-control commands (a stop waits up to 30 seconds before the process is killed)
- Database/API/Service Broker validation
- Update checks (signed manifest, S3 with GitHub fallback), trusted-source rules, and verified downloads
- `Updates/`: signed manifest schema 2 and parser, signature verifier, update policy, versioned layout and junction handling, apply scheduler and orchestrator, busy-status and control pipes, updater settings and state
- Fee Processor interval parsing, Git updates, deployment, backup, and logging
- Shared status models

## Installer

Both FeeSyncer installers copy four publish trees into a versioned layout.
Installed paths are:

```text
{app}\versions\<version>\FeeSyncer.Sms.exe
{app}\versions\<version>\Agent\FeeSyncer.Agent.exe
{app}\versions\<version>\Tray\FeeSyncer.Tray.exe
{app}\versions\<version>\Console\FeeSyncer.Console.exe
{app}\current  ->  versions\<version>      (directory junction)
```

Services, shortcuts and the tray relaunch use `{app}\current\...`. An upgrade
from the older flat layout installs the new files first, switches the junction
and service registrations, and only then removes the flat files. The installer
records `InstallPath`, `InstalledVersion`, `Flavor` and `LayoutVersion` under
`HKLM\SOFTWARE\Munywele\FeeSyncer`; this registry key is the only contract with
the Updater installer.

The installer creates both services as `LocalSystem` with delayed-auto startup
and leaves them stopped after a fresh install. It does not write configuration.
Tray selection controls Start Menu and all-users Startup shortcuts. Console
selection currently has no behavioral effect beyond the binaries that are
always copied. A silent uninstall always keeps the ProgramData configuration
and logs; an interactive uninstall asks.

`FeeSyncer-Updater-Setup-<version>.exe` (`installer/updater.iss`) is a separate
installer with its own `AppId` and version that registers the
`FeeSyncer.Updater` service and an administrators-only
`ProgramData\...\Updates` directory. See
[Silent Auto-Updater](silent-auto-updater.md).

Known installer limitations:

- Framework runtime detection checks `Microsoft.NETCore.App 10` but not the WPF Desktop Runtime.
- Agent service registry cleanup is less defensive than SMS cleanup.
- The ProgramData/log directory permissions are not hardened by the installer.
- Installers are not Authenticode-signed; self-update relies on the pinned-key manifest signature, HTTPS, exact size, and SHA-256 verification.

## Build and Release

```powershell
./publish.ps1             # self-contained, four outputs
./publish-framework.ps1   # framework-dependent, four outputs
dotnet test -c Release
```

Release output:

- Four self-contained ZIPs: SMS, Agent, Tray, Console
- Self-contained installer, framework-dependent installer, and Updater installer
- Two update payload ZIPs (self-contained and framework-dependent)
- Signed `latest.json` (manifest schema 2) with the detached `latest.json.sig`, on the GitHub release and on S3
- Public S3 channel under `https://s3.munywele.co.ke/fee-syncer/`: `latest.json`, `latest.json.sig`, and the three installers plus two payloads under `<version>/`, uploaded in 8 MB parts

Workflows:

| Workflow | Role |
|---|---|
| `ci.yml` | Build, format check, all tests, publish checks, installer compile checks, installer layout smoke test; non-documentation pushes and manual dispatch, not pull requests |
| `release-pr.yml` | Opens or updates the `develop` -> `main` release PR when shipped code changed |
| `release.yml` | After CI succeeds on `main`, on a version tag push, or manual dispatch from `main` / with an existing tag on `main`: tag, build, sign, draft GitHub release, verify its assets, publish it, then publish S3; a failed run deletes its draft release and tag |
| `publish-s3.yml` | Manual retry of the S3 step for an existing release tag |
| `renovate-refresh.yml` | Weekly rebase request for stale Renovate PRs |

The release flow uses conventional commits to generate a no-prefix tag.
Signing is mandatory (`UPDATE_SIGNING_KEY` in the `release-signing`
environment; the signature must verify against a pinned key before a release
ships). Public clients read the S3 `latest.json` manifest first and fall back
to the public GitHub release manifest when necessary.

## Packages

Important direct product dependencies:

| Package | Version |
|---|---:|
| Dapper | 2.1.100 |
| Microsoft.Data.SqlClient | 7.1.2 |
| Microsoft.Extensions.Hosting | 10.0.11 (Sms, Updater), 11.0.1 (Agent) |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.11 (Sms, Updater), 11.0.1 (Agent) |
| Microsoft.Extensions.Http | 10.0.11 (Sms, Updater), 11.0.1 (Agent) |
| H.NotifyIcon.Wpf | 2.4.1 |
| MQTTnet | 5.2.0.1603 |
| System.ServiceProcess.ServiceController | 11.0.1 |
| CliWrap | 3.10.5 |
| LibGit2Sharp | 0.32.0 |
| Serilog (with Console, File, Compact formatter, Extensions.Logging sinks) | 4.4.0 |

## Tests

There are 223 xUnit tests in 24 source files:

| Project | Tests | Main coverage |
|---|---:|---|
| SMS | 23 | Sender results/backoff and retryable statuses, processor flows, tray compatibility source checks |
| Agent | 36 | Hosting and standardized logging, contracts/hashing, lease fencing, redacted debug samples, school API mapping, HTTP diagnostics, MQTT control/events, wake signal |
| Tray | 164 | Tray icon lifecycle, local API diagnostics, update checker (signature, fallback), verified downloads, manifest schema and OpenSSL interop, update policy, updater engine/apply/rollback, control and busy-status pipes, service restarter |

There are no live database, broker, installer, or end-to-end integration tests.
Operational UI and Agent orchestration coverage remains limited.

## Known Implementation Risks

- Secrets are plain JSON and development settings must never contain production credentials.
- SMS processing has no cross-process database lease.
- Heartbeats are sent from the work loop, so a long job delays them.
- The student JSON schema fixture must be reconciled with the current serializer fields.
- The manual notification Amount input is currently not inserted.
- Pull requests do not run CI (the `pull_request` trigger in `ci.yml` is commented out).
- The Updater has not been exercised against real Servy-managed services or a production VM; see [Silent Auto-Updater](silent-auto-updater.md).
