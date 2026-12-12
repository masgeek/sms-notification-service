# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

FeeSyncer (repo `sms-notification-service`) is a .NET 10, Windows-only suite (`FeeSyncer.slnx`) with two independent background services plus management UIs. Branching: work on `develop`; release PRs go `develop` -> `main`. Version lives in `Directory.Build.props`.

| Project | Role |
|---|---|
| `src/Sms` | Worker service `FeeSyncer.Sms`: SQL Server `dbo.sms_notifications` -> HTTP POST to central API |
| `src/Agent` | Worker service `FeeSyncer.Agent`: school integration (student/fee sync, payments) via central gateway + local school API |
| `src/Updater` | Worker service `FeeSyncer.Updater` (separate installer): signed-manifest check, staging, drained restart, health check, rollback; see `docs/silent-auto-updater.md` |
| `src/Shared` | Config path resolution, Serilog setup, service control/monitoring, update checking/download, fee-processor deploy helpers |
| `src/Tray` | WPF (`net10.0-windows`) tray app that manages both services, config, enrollment, logs, self-update |
| `src/Console` | Console service monitor |

Tests: `tests/{Sms,Agent,Tray}` (xUnit + Moq + FluentAssertions, no live SQL/MQTT/school API needed). `docs/PROJECT_SUMMARY.md` is a detailed reference; source is authoritative when they differ.

## Commands

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release
dotnet test tests/Sms/FeeSyncer.Sms.Tests.csproj --filter "FullyQualifiedName~WorkerTests"   # single class/test
dotnet format FeeSyncer.slnx --verify-no-changes     # CI enforces formatting
dotnet run --project src/Sms/FeeSyncer.Sms.csproj    # also src/Agent, src/Tray
./publish.ps1                                        # self-contained win-x64 -> build/{service,agent,tray,console}
./publish-framework.ps1                              # framework-dependent -> build/*-framework
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer.iss
```

- NuGet lock files (`packages.lock.json`, `RestorePackagesWithLockFile`) are committed; CI caches on them. Regenerate with `dotnet restore --force-evaluate` after changing package versions.
- `Sms` has `WarningsAsErrors=nullable`.
- CI (`tests.yml`) runs build, `dotnet format --verify-no-changes`, tests, then publishes tray/console and compiles both Inno Setup installers against placeholder `build/` folders (`installer/code/*.iss` are included by the two top-level `.iss` files — keep both in sync).

## Architecture

**SMS pipeline** (`src/Sms`): `TableChangeListener` (startup catch-up + one-shot `SqlDependency`/Service Broker notifications, re-subscribed after each) and `RetryPoller` (timer) both call the singleton `NotificationProcessor`, which serializes batches with a zero-wait `SemaphoreSlim` (overlapping triggers are skipped, not queued). Repository (Dapper) pulls up to 100 eligible rows; `SmsApiService.SendAsync` makes one HTTP call. 2xx = processed; 408/5xx/transport errors = retry with exponential backoff and +/-20% jitter; other failures (incl. 429) are cancelled immediately. There is no DB claim state, so running multiple Sms instances duplicates sends. `SmsService:SmsApiUrl` is derived in `Program.cs` from `FeeSyncer:BaseUrl` + endpoint, not configured directly.

**School Agent** (`src/Agent/SchoolIntegration`): MQTT carries metadata-only wake hints; HTTP is authoritative (lease from central gateway -> loopback school API via `IStudentAdapter` -> resumable page uploads / payment completion). HTTP is polled periodically regardless of MQTT state; MQTT only speeds up the next check, and the same connection publishes retained presence/events. Contract fixtures in `tests/contracts/` (student-record v1 schema) back `StudentSyncContractTests`. See `docs/school-integration.md`.

**Configuration layering** (`Shared/ConfigPathResolver`, `Agent/AgentConfiguration`): packaged `appsettings.json` -> env-specific JSON -> env vars -> CLI args -> machine files in `C:\ProgramData\Munywele\FeeSyncer\` (`appsettings.json` for Sms+Tray, `agentsettings.json` for Agent; later wins). The Debug/Release split is a **compile-time `#if DEBUG`** (`ConfigPathResolver.IsDevelopment()`), not `DOTNET_ENVIRONMENT`: Debug builds skip the ProgramData files. Logs go to `ProgramData\...\logs\` via Serilog (`Shared/Logging`).

**Tray <-> services**: Tray controls the two Windows services (`FeeSyncer.Sms`, `FeeSyncer.Agent`) through `Shared` service-control code, edits their config files, performs agent enrollment (`POST /api/agent/enroll` stores the `fsk_` token in `agentsettings.json`), and self-updates from hash/size-verified installers (S3 manifest `latest.json` with GitHub-release fallback; `TrustedUpdateSource`, `UpdateChecker`, `UpdateDownloadService`).

**Known gotcha**: `TaskbarIcon.ForceCreate(enablesEfficiencyMode: false)` in `Tray/TrayIcon.cs` is required for Windows Server 2016 compatibility; `tests/Sms/TrayIconForceCreateTests` guards it via source-text check — don't remove it.

## Conventions

- Log lines use bracketed category prefixes, e.g. `[App]`, `[Config]`, `[Queue]`.
- Config files hold plaintext credentials; never commit production values.
