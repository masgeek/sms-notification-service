# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

FeeSyncer (repo `sms-notification-service`) is a .NET 10, Windows-only suite (`FeeSyncer.slnx`) with two independent background services, an optional updater service, and management UIs. Branching: work on `develop`; release PRs go `develop` -> `main`. `Directory.Build.props` holds a placeholder version (`1.0.0`); the release workflow writes the real version into it in its build workspace only.

| Project | Role |
|---|---|
| `src/Sms` | Worker service `FeeSyncer.Sms`: SQL Server `dbo.sms_notifications` -> HTTP POST to central API |
| `src/Agent` | Worker service `FeeSyncer.Agent`: school integration (student/fee sync, payments) via central gateway + local school API |
| `src/Updater` | Worker service `FeeSyncer.Updater` (separate installer): signed-manifest check, staging, drained restart, health check, rollback; see `docs/silent-auto-updater.md` |
| `src/Updater` | Worker service `FeeSyncer.Updater` (own installer, `installer/updater.iss`): checks the signed manifest, stages payload zips under `versions\<ver>`, applies them behind a busy gate, rolls back on failed health checks |
| `src/Shared` | Config path resolution, Serilog setup, service control/monitoring, update checking/download, signed-manifest/updater engine (`Shared/Updates`), busy-status pipes, fee-processor deploy helpers |
| `src/Tray` | WPF (`net10.0-windows`) tray app that manages both services, config, enrollment, logs, self-update |
| `src/Console` | Console service monitor |
| `src/TrayLauncher` | Tiny self-contained exe the shortcuts start: runs the newest Tray build and falls back to an older one if it dies during startup (`Shared/Updates/TrayComponent.cs` is compiled into it; see `docs/silent-auto-updater.md`) |

Tests: `tests/{Sms,Agent,Tray}` (xUnit + Moq + FluentAssertions, no live SQL/MQTT/school API needed; `tests/Tray` also holds the updater and update-manifest tests). `docs/PROJECT_SUMMARY.md` is a detailed reference; source is authoritative when they differ.

## Commands

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release
dotnet test tests/Sms/FeeSyncer.Sms.Tests.csproj --filter "FullyQualifiedName~WorkerTests"   # single class/test
dotnet format FeeSyncer.slnx --verify-no-changes     # CI enforces formatting
dotnet run --project src/Sms/FeeSyncer.Sms.csproj    # also src/Agent, src/Tray
./publish.ps1                                        # self-contained win-x64 -> build/{service,agent,tray,console,updater}
./publish-framework.ps1                              # framework-dependent -> build/*-framework
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer.iss   # also installer-framework.iss, updater.iss
```

- NuGet lock files (`packages.lock.json`, `RestorePackagesWithLockFile`) are committed; CI caches on them. Regenerate with `dotnet restore --force-evaluate` after changing package versions.
- `Sms` has `WarningsAsErrors=nullable`.
- Releases: `release-pr.yml` (develop -> main PR, only when shipped code changed), `release.yml` (tag, build, sign `latest.json`, draft GitHub release, verify assets, publish, then S3; manual runs only from `main` or for an existing tag on `main`), `publish-s3.yml` (manual S3 retry). Signing is mandatory; see `docs/update-signing-key.md`.
- CI (`ci.yml`) runs build, `dotnet format --verify-no-changes`, tests, then publishes tray/console, compiles the self-contained, framework and updater Inno Setup installers against placeholder `build/` folders, and runs `scripts/ci-installer-smoke.ps1` (install, flat-to-versioned migration, uninstall). (`installer/code/*.iss` are included by `installer.iss` and `installer-framework.iss` — keep both in sync).

## Architecture

**SMS pipeline** (`src/Sms`): `TableChangeListener` (startup catch-up + one-shot `SqlDependency`/Service Broker notifications, re-subscribed after each) and `RetryPoller` (timer) both call the singleton `NotificationProcessor`, which serializes batches with a zero-wait `SemaphoreSlim` (overlapping triggers are skipped, not queued). Repository (Dapper) pulls up to 100 eligible rows; `SmsApiService.SendAsync` makes one HTTP call. 2xx = processed; 401/403/408/429/5xx and transport errors = retry with exponential backoff and +/-20% jitter (cancelled once `max_retries` is reached); other 4xx are cancelled immediately. Marking a row `PROCESSED` is retried up to 3 times so a failed status write does not cause a duplicate send; a failure on one row does not stop the rest of the batch. A 30 s sweep re-registers a dormant `SqlDependency` subscription. There is no DB claim state, so running multiple Sms instances duplicates sends. `SmsService:SmsApiUrl` is derived in `Program.cs` from `FeeSyncer:BaseUrl` + endpoint, not configured directly.

**School Agent** (`src/Agent/SchoolIntegration`): MQTT carries metadata-only wake hints; HTTP is authoritative (lease from central gateway -> loopback school API via `IStudentAdapter` -> resumable page uploads / payment completion). HTTP is polled periodically regardless of MQTT state (including `MqttEnabled=false`); MQTT only speeds up the next check, and the same connection publishes retained presence/events. Auth (401/403) and protocol (404/405 on non-lease calls) errors make the worker wait 5 minutes and keep polling rather than stop; 429 honours `Retry-After` capped at 1 hour; other transient errors back off exponentially with jitter. The MQTT connection refuses `ws://` to a non-loopback broker when the agent token would be used as the username. Contract fixtures in `tests/contracts/` (student-record v1 schema) back `StudentSyncContractTests`. See `docs/school-integration.md`.

**Configuration layering** (`Shared/ConfigPathResolver`, `Agent/AgentConfiguration`): Sms: packaged `appsettings.json` -> env-specific JSON -> env vars -> CLI args -> machine `appsettings.json` in `C:\ProgramData\Munywele\FeeSyncer\` (later wins). Agent: packaged -> env-specific JSON -> machine `appsettings.json` -> machine `agentsettings.json` -> env vars -> CLI args, in every build. The Debug/Release split is a **compile-time `#if DEBUG`** (`ConfigPathResolver.IsDevelopment()`), not `DOTNET_ENVIRONMENT`: Debug Sms builds skip the ProgramData file. Logs go to `ProgramData\...\logs\` via Serilog (`Shared/Logging`).

**Tray <-> services**: Tray controls the two Windows services (`FeeSyncer.Sms`, `FeeSyncer.Agent`) through `Shared` service-control code, edits their config files, performs agent enrollment (`POST /api/agent/enroll` stores the `fsk_` token in `agentsettings.json`), and self-updates from hash/size-verified installers (S3 manifest `latest.json` with GitHub-release fallback, both needing a valid detached `latest.json.sig` against the key pinned in `UpdateSigningKeys`; `TrustedUpdateSource`, `UpdateChecker`, `UpdateDownloadService`). Its Automatic Updates window talks to `FeeSyncer.Updater` over a named pipe.

**Install layout and updater** (`installer/`, `src/Updater`, `Shared/Updates`): both FeeSyncer installers lay each release out as `{app}\versions\<ver>` with an `{app}\current` junction, register services against `current\...` (delayed-auto), and record `HKLM\SOFTWARE\Munywele\FeeSyncer` (`InstallPath`, `InstalledVersion`, `Flavor`, `LayoutVersion`). `FeeSyncer.Updater` reads that key, verifies the signed manifest, stages the payload zip, applies it (`ApplyMode` Immediate/InWindow/AtRestart) only when both services report idle on their status pipes, and flips the junction back on a failed health check. Shipped vs planned: `docs/silent-auto-updater.md`.

**Known gotcha**: `TaskbarIcon.ForceCreate(enablesEfficiencyMode: false)` in `Tray/TrayIcon.cs` is required for Windows Server 2016 compatibility; `tests/Sms/TrayIconForceCreateTests` guards it via source-text check — don't remove it.

## Conventions

- Log lines use bracketed category prefixes, e.g. `[App]`, `[Config]`, `[Queue]`.
- Config files hold plaintext credentials; never commit production values.
