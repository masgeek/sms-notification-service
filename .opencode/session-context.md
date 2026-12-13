# Session Context

Refreshed 2026-12-13 from the source on `develop` (`1a62f8b`). The sections after
"Recent Work" are the notes from the 2026-07-19 session and are kept as history.

## Current State

- **Branch:** work on `develop`; release PRs go `develop` -> `main`
- **Tests:** 223 xUnit tests (SMS 23, Agent 36, Tray 164)
- **Projects:** Sms, Agent, Updater, Shared, Tray, Console (`FeeSyncer.slnx`)
- **Workflows:** `ci.yml`, `release-pr.yml`, `release.yml`, `publish-s3.yml`, `renovate-refresh.yml` (the old `tests.yml` and the auto-review workflow no longer exist)
- **Open work:** PR #110 (`feature/updater-extras`) is not merged; the silent updater is only partly built (see `docs/silent-auto-updater.md`)

## Recent Work

- Review fixes (PRs #91-#96): SMS retries 401/403/408/429/5xx with backoff; `PROCESSED` status write retried; `SqlDependency` listener start/stop locking and re-registration sweep; Agent worker backs off instead of stopping on auth/protocol errors, `Retry-After` capped at 1 hour; MQTT refuses `ws://` to non-loopback hosts; graceful service stop in the tray; tray notification and icon-handle fixes; silent uninstall keeps configuration and logs; `release.yml` hardening, manual runs only from `main`
- Updater and release work (PRs #98-#109): signed manifest schema 2 and `latest.json.sig`, mandatory CI signing with a pinned public key, `FeeSyncer.Updater` service and its installer, versioned `versions\<ver>` + `current` install layout, Tray Automatic Updates window, draft-then-verify GitHub releases, S3 multipart upload, manual Publish S3 workflow, release PRs only for shipped code, releasing an existing tag

## What We Did on 2026-07-19

### 1. Console app integration into installer + CI/CD + publish scripts
- `publish.ps1` / `publish-framework.ps1` — added console app publish
- `installer.iss` / `installer-framework.iss` — added ConsoleAppName, ConsoleDir, [Files] entries
- `installer/code/globals.iss` — InstallConsoleApp, ShouldInstallConsoleApp
- `installer/code/wizard.iss` — console app checkbox wizard page
- `installer/code/install.iss` — MaybeStartConsoleApp procedure
- `installer/code/uninstall.iss` — kills console app via taskkill
- Commits: `0b5cf05`, `fe3b413`

### 2. Build directory restructuring (publish → build/)
- Output now goes to `build/service/`, `build/tray/`, `build/console/`
- Framework-dependent: `build/service-framework/`, etc.
- `.gitignore` — replaced `publish*` with `build/`
- Installer [Files] sources updated to `../build/...` paths
- CI dummy folders updated
- Commits: `fe3b413`

### 3. Zip splitting (fix duplicate filename clash)
- Each component zipped separately to avoid DLL clashes
- `FeeSyncer-sms-win-x64.zip`
- `FeeSyncer-tray-win-x64.zip`
- `FeeSyncer-console-win-x64.zip`
- Commits: `bcf8e53`, `b7014e5`

### 4. Server 2016 compatibility fix
- **Root cause:** `H.NotifyIcon.Wpf` `TaskbarIcon.ForceCreate()` defaults to enabling EcoQoS mode, which calls `SetProcessQualityOfServiceLevel` — unavailable on Server 2016 (build 14393)
- **Fix:** `_icon.ForceCreate(enablesEfficiencyMode: false);`
- Commit: `c514ea5` (on `fix/tray-compatibility`, now merged)

### 5. Guard test for ForceCreate
- Source-text check in `TrayIconForceCreateTests` ensuring efficiency mode stays disabled
- Commit: `c1ff9e1` (merged via PR #45)

## CI Status
- `fix/tray-compatibility` merged into `develop` via PR #45
- `develop` is behind origin by 2 commits — pull before working

## Key Files Modified Today
- `publish.ps1`, `publish-framework.ps1`
- `installer/installer.iss`, `installer/installer-framework.iss`
- `installer/code/globals.iss`, `wizard.iss`, `install.iss`, `uninstall.iss`
- `.github/workflows/tests.yml` (now `ci.yml`), `.github/workflows/release.yml`
- `.gitignore`
- `src/Tray/TrayIcon.cs` (ForceCreate fix)
- `tests/Sms/TrayIconForceCreateTests.cs` (new)
- `docs/PROJECT_SUMMARY.md`, `docs/deployment.md`
- `docs/tray-app-checklist.md`, `docs/tray-app-plan.md`
