# Deployment Guide

## Installer Options

Download one of these assets from GitHub Releases:

| Installer | Use when |
|---|---|
| `FeeSyncer-Setup-<version>.exe` | The target should not require a preinstalled .NET runtime |
| `FeeSyncer-Framework-Setup-<version>.exe` | .NET 10 Runtime and Desktop Runtime are already installed |
| `FeeSyncer-Updater-Setup-<version>.exe` | Optional, separate: installs the `FeeSyncer.Updater` silent-update service (see [Silent Updates](#silent-updates)) |

Run the installer as Administrator. Unsigned builds can trigger Windows
SmartScreen; select **More info > Run anyway** only after verifying the source
and checksum of the installer.

## Installed Layout

```text
C:\Program Files\FeeSyncer\
|-- versions\<version>\
|   |-- FeeSyncer.Sms.exe
|   |-- Agent\FeeSyncer.Agent.exe
|   |-- Tray\FeeSyncer.Tray.exe
|   `-- Console\FeeSyncer.Console.exe
`-- current  ->  versions\<version>      (directory junction)
```

Services, shortcuts and the tray relaunch use paths under `current\`, for
example `C:\Program Files\FeeSyncer\current\Agent\FeeSyncer.Agent.exe`. An
upgrade from an older flat install (binaries directly under
`C:\Program Files\FeeSyncer`) migrates to this layout and then removes the flat
files. The installer also writes `InstallPath`, `InstalledVersion`, `Flavor` and
`LayoutVersion` under `HKLM\SOFTWARE\Munywele\FeeSyncer`.

Machine data is stored separately:

```text
C:\ProgramData\Munywele\FeeSyncer\appsettings.json
C:\ProgramData\Munywele\FeeSyncer\agentsettings.json
C:\ProgramData\Munywele\FeeSyncer\logs\
```

The installer copies all four applications and creates `FeeSyncer.Sms` and
`FeeSyncer.Agent` under `LocalSystem` with delayed-auto startup. On a fresh
install both services are left stopped so they can be configured first. The installer does not prompt for
or write database passwords, API tokens, or enrollment codes.

If selected, the tray receives Start Menu and all-users Startup-folder shortcuts
and opens with `--setup` after installation.

## First-Time Setup

1. Open `C:\Program Files\FeeSyncer\current\Tray\FeeSyncer.Tray.exe --setup`.
2. Configure the SMS database, gateway URL, token, retry values, and logging.
3. Validate the SMS database, API, and Service Broker connections.
4. Configure local Agent API and MQTT values.
5. Generate an `enroll_...` code centrally and select **Enroll / Re-enroll**.
6. Start each service from the Control Panel after its validation succeeds.

Configuration files currently contain credentials as plain JSON. Apply suitable
NTFS access controls to the ProgramData directory and avoid sharing diagnostic
archives without reviewing them for secrets.

## Build From Source

Requirements:

- .NET 10 SDK
- Inno Setup 6
- Windows x64 build host for installer validation

Publish self-contained applications:

```powershell
./publish.ps1
./publish.ps1 -Clean
```

Outputs:

```text
build\service\
build\agent\
build\tray\
build\console\
build\updater\
```

Publish framework-dependent applications:

```powershell
./publish-framework.ps1
```

Outputs:

```text
build\service-framework\
build\agent-framework\
build\tray-framework\
build\console-framework\
build\updater-framework\
```

Build installers:

```powershell
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer.iss
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer-framework.iss
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\updater.iss
```

Run validation:

```powershell
dotnet restore
dotnet build -c Release
dotnet format --verify-no-changes
dotnet test -c Release --no-build
```

## Manual Service Installation

Servy is preferred when `servy-cli` is installed:

```powershell
winget install servy

servy-cli install --name="FeeSyncer.Sms" --displayName="FeeSyncer SMS" --path="C:\Program Files\FeeSyncer\current\FeeSyncer.Sms.exe" --startupDir="C:\Program Files\FeeSyncer\current" --startupType="AutomaticDelayedStart" --enableHealth --heartbeatInterval=10 --maxFailedChecks=3 --recoveryAction="RestartProcess" --maxRestartAttempts=3 --quiet
servy-cli install --name="FeeSyncer.Agent" --displayName="FeeSyncer Agent" --path="C:\Program Files\FeeSyncer\current\Agent\FeeSyncer.Agent.exe" --startupDir="C:\Program Files\FeeSyncer\current\Agent" --startupType="AutomaticDelayedStart" --enableHealth --heartbeatInterval=10 --maxFailedChecks=3 --recoveryAction="RestartProcess" --maxRestartAttempts=3 --quiet
```

The installer configures Servy stdout/stderr files under
`C:\ProgramData\Munywele\FeeSyncer\logs` with daily and 10 MB rotation. If
`servy-cli` is not installed or cannot configure a service, the installer uses
the native fallback:

```powershell
sc.exe create FeeSyncer.Sms binPath= "C:\Program Files\FeeSyncer\current\FeeSyncer.Sms.exe" start= delayed-auto obj= LocalSystem
sc.exe create FeeSyncer.Agent binPath= "C:\Program Files\FeeSyncer\current\Agent\FeeSyncer.Agent.exe" start= delayed-auto obj= LocalSystem

sc.exe description FeeSyncer.Sms "Listens for SMS notifications and sends them to the central API"
sc.exe description FeeSyncer.Agent "Synchronizes school data with the central gateway"

sc.exe failure FeeSyncer.Sms reset= 86400 actions= restart/300000/restart/5000/restart/5000
sc.exe failure FeeSyncer.Agent reset= 86400 actions= restart/300000/restart/5000/restart/5000
```

The tray Control Panel uses the same Servy-first strategy and the same
delayed-auto startup, including in its native fallback.

## Service Management

```powershell
sc.exe query FeeSyncer.Sms
sc.exe query FeeSyncer.Agent

sc.exe start FeeSyncer.Sms
sc.exe start FeeSyncer.Agent

sc.exe stop FeeSyncer.Sms
sc.exe stop FeeSyncer.Agent
```

## Logging

Application logs are written to:

```text
C:\ProgramData\Munywele\FeeSyncer\logs\
```

Every FeeSyncer process (Sms, Agent, Updater, Tray, Console) writes JSON logs
with the same rotation rules. The installer registers a `FeeSyncer.Sms` source
in the standard Windows **Application** Event Log.

Rotation is configured once for all processes in
`C:\ProgramData\Munywele\FeeSyncer\logsettings.json` (optional; defaults apply
when it is missing). Changes take effect when a service restarts.

The same values are editable in the Tray under **Settings > Logging > Log Rotation**;
**Save All** writes `logsettings.json` and removes the older per-service retention and
size keys so the shared values apply.

```json
{
  "Log": {
    "RetentionDays": 7,
    "MaxFileSizeMb": 10,
    "MaxTotalSizeMb": 500,
    "MaxFileCount": 60,
    "RollingInterval": "Day"
  }
}
```

| Setting | Default | Meaning |
|---|---|---|
| `RetentionDays` | 7 (Updater 14) | Days to keep files, 1-365. Older files are deleted. |
| `MaxFileSizeMb` | 10 | A file rolls to a new one at this size, 1-1024. |
| `MaxTotalSizeMb` | 500 | Cap for the whole log folder. The oldest files are deleted first, hourly, and the newest file of each process is kept. `0` turns the cap off. |
| `MaxFileCount` | 60 | Most rolled files kept per process (Sms, Agent, ...), the oldest deleted first, 0-10000. `0` means no limit. |
| `RollingInterval` | `Day` | `Hour`, `Day`, `Month`, `Year` or `Infinite`. |

Precedence, lowest to highest: built-in defaults, `logsettings.json`, the
process's own configuration (`Log:*` keys, or environment variables such as
`Log__RetentionDays`), then the older per-service keys
(`SmsService:LogRetentionDays`, `SmsService:MaxLogFileSizeMb`,
`Agent:LogRetentionDays`, `Agent:MaxLogFileSizeMb`), which still work and win
when set. Debug builds ignore the ProgramData file. The Tray launcher's own
`%LOCALAPPDATA%\FeeSyncer\logs\tray-launcher.log` is separate and is deleted
when it passes 256 KB.

## Upgrades

The tray can install an available update directly. It first verifies the
signature of the update manifest against the public key pinned in the code
(an unsigned or invalid manifest is rejected), then downloads the installer to
the current user's local update directory, validates the HTTPS origin, exact
size, and SHA-256 checksum, requests administrator permission, then exits. The
installer preserves ProgramData configuration and logs, restores the previous
running state of both services, and relaunches the tray after success. Each
upgrade installs a new `versions\<version>` folder and re-points `current`.

The installer executable itself is not Authenticode-signed, so Windows displays
**Unknown publisher**. Operators should cancel if the tray reports any size,
checksum, or signature failure. Manual upgrades use the same service-state
preservation behavior.

### Silent Updates

Installing `FeeSyncer-Updater-Setup-<version>.exe` on a machine that already
uses the versioned layout adds the optional `FeeSyncer.Updater` service
(`LocalSystem`). It checks the signed manifest, stages the new version under
`versions\`, applies it only while both services report idle, and rolls back by
flipping `current` if the health check fails. Settings live in
`C:\ProgramData\Munywele\FeeSyncer\updatersettings.json`. The tray's
**Automatic Updates** window shows its status, and **Settings > SMS Service > Tray
behavior** sets both check intervals: how often the tray checks, and how often the
Updater service checks (`checkIntervalMinutes`, default 6 hours). The Updater setting
is only enabled when `updatersettings.json` exists, and saving it changes nothing else
in that file. Read
[Silent Auto-Updater](silent-auto-updater.md) for what is shipped and what is
still planned before enabling it on production machines.

## Uninstall

The uninstaller stops and removes both services and asks whether ProgramData
configuration and logs should be retained. A silent uninstall
(`/VERYSILENT`) never deletes that directory. Preserve it if the machine will
be reinstalled or if credentials and diagnostics are still needed. The
`FeeSyncer Updater` installer is removed separately.
Servy-managed services are removed through `servy-cli`; native services and
Servy removal failures fall back to `sc.exe delete`.

## CI/CD

| Workflow | Trigger | Purpose |
|---|---|---|
| `ci.yml` (CI) | Non-documentation pushes, manual | Build, format, all tests, publish checks, installer compile checks (self-contained, framework, updater), installer layout smoke test |
| `release-pr.yml` (Release PR) | Successful CI on `develop`, manual | Create/update the `develop` to `main` release PR, only when shipped code changed since `main` (`force` input overrides) |
| `release.yml` (Release) | Successful CI on `main`, push of a `<major>.<minor>.<patch>` tag, manual (from `main`, or with the `tag` of an existing tag on `main`) | Tag when shipped code changed, build, sign the manifest, create a draft GitHub release, verify its assets, publish it, then publish the S3 channel. On failure the draft release and the tag created by that run are removed |
| `publish-s3.yml` (Publish S3) | Manual, with a release `tag` | Retry the S3 publish for an existing release (re-signs the manifest, then publishes a release that is still a draft) |
| `renovate-refresh.yml` (Renovate Refresh) | Weekly, manual | Ask Renovate to rebase PRs older than 60 days |

Release assets are four self-contained ZIPs for SMS, Agent, Tray, and Console,
the self-contained, framework-dependent and updater installers, two update
payload ZIPs, and `latest.json` with its detached signature `latest.json.sig`.
The release workflow also publishes the three installers and two payloads to the
public `fee-syncer` S3 bucket under `<version>/`, uploaded in 8 MB parts, and
publishes `https://s3.munywele.co.ke/fee-syncer/latest.json` and
`latest.json.sig` after all versioned objects.
The tray and the Updater use the public GitHub release manifest as a fallback
only when the S3 manifest is unavailable or invalid. Both manifests declare
exact installer sizes and SHA-256 checksums and must verify against the pinned
signing key (see [Update Signing Key](update-signing-key.md)). Manual
`release.yml` runs are limited to `main` or to an existing tag on `main`.

Configure these repository secrets before running a release:

```text
S3_ACCESS_KEY_ID
S3_SECRET_ACCESS_KEY
UPDATE_SIGNING_KEY      (in the release-signing environment)
APP_PRIVATE_KEY         (GitHub App used by the release PR and tag cleanup)
```

and the repository variable `APP_CLIENT_ID` for that GitHub App.

The S3 account needs write access to `s3://fee-syncer`, while anonymous users
need read-only access through `https://s3.munywele.co.ke/fee-syncer/`. The
administrative console at `https://s3-console.munywele.co.ke` is not used by the
application.

## Troubleshooting

### SMS service does not start

1. Verify `C:\ProgramData\Munywele\FeeSyncer\appsettings.json`.
2. Confirm the connection string and bearer token are populated.
3. Confirm Service Broker is enabled.
4. Review ProgramData logs and the Windows Application log.

```sql
SELECT name, is_broker_enabled
FROM sys.databases
WHERE name = 'school';
```

### Notifications do not process

1. Confirm the table is `dbo.sms_notifications` with the documented columns.
2. Check for `[Listener]` registration messages.
3. Check `[Poll]`, `[Queue]`, and `[SMS]` messages.
4. Inspect `status`, `retry_count`, `retry_after`, and `description_json`.

### Agent does not discover work

1. Verify `agentsettings.json` and a valid `fsk_...` token.
2. Verify the gateway and loopback local API from the tray diagnostics.
3. Test the MQTT WebSocket endpoint and credentials.
4. Confirm HTTP polling continues while MQTT reconnects and that retained presence returns online after recovery.
5. Review `[Agent]` and MQTT-related logs.

### Enrollment fails

1. Generate a fresh code; codes expire after 15 minutes and are single-use.
2. Verify the central base URL and enrollment endpoint.
3. Ensure the response returns an `fsk_...` token.
4. Confirm the Agent service can be restarted by the current user.

### Tray does not start automatically

1. Verify `C:\Program Files\FeeSyncer\current\Tray\FeeSyncer.Tray.exe` exists (the `current` junction points at the active `versions\<version>` folder).
2. Inspect the all-users Startup folder for the FeeSyncer shortcut.
3. Run the executable manually and inspect ProgramData logs.
