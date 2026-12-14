# Changelog

All notable changes to this project are documented in this file.

## [Unreleased]

### ✨ Features

- **updates:** default update checks to every 3 hours (28d7a54)
- **tray:** set the Updater service check interval from Settings (701964b)
- **tray:** edit shared log rotation settings (incl. max files and total size) in Settings (da1e406)
- **logging:** add MaxFileCount to cap how many rolled log files are kept per process (e98d121)
- **logging:** global log rotation settings and total size cap for all services (a22d1df)

### 📝 Documentation

- **changelog:** update changelog with new tray feature and reorganize entries (ce4c1e8)
- **changelog:** update changelog with recent features, fixes and docs (86b3655)

## [5.3.0] - 2026-12-13

### ✨ Features

- **updater:** sync Add/Remove Programs version after payload swap (ca8cec9)

## [5.2.0] - 2026-12-13

### ✨ Features

- **tray:** show progress and results in the Automatic Updates window (f6b9fac)

## [5.1.0] - 2026-12-13

### ⚠️ BREAKING CHANGES

- **updates:** add default signing key for manifest verification — Existing code that relied on an empty list (e.g., allowing any signature) will now reject updates unless they match the new key
- **dotnet:** downgrade CI .NET SDK to 10.0 and adjust clean script — CI now builds with .NET 10, may fail if code requires .NET 11
- **deps:** Update package versions across all projects — downgrade of Microsoft.Extensions.Http may remove APIs used by tests

### ✨ Features

- **installer:** install the Tray launcher and point shortcuts at it (d142bda)
- **updater:** update the Tray independently, with a launcher that falls back (b843976)
- **updater:** alerts, release notes, delta payloads, LAN source and status in the heartbeat (048874d)
- **updater:** mandatory CI signing, versioned installer layout, smoke test (e218b85)
- **updater:** Debug-only dev switches, local test bench script and walkthrough (c1dc2e0)
- **tray:** Automatic Updates window (status, check, update now, pause) (afb76d8)
- **updater:** payload zips, per-flavor payloads in the signed manifest, updater installer, install registry contract (df0466f)
- **updater:** FeeSyncer.Updater service project, control pipe, worker loop (f4bdea9)
- **updater:** check-and-stage engine with signature, size and hash verification (bc5fec0)
- **updater:** versioned layout, apply scheduler, apply/rollback orchestrator, settings and state (a5ff42e)
- **agent:** publish busy status for sync jobs, payments and fee-processor deploys (018f78a)
- **updater:** signed manifest v2, update policy, service restarter, busy status pipe (6fcb2d2)

### 🐛 Bug fixes

- **tray:** retry notification icon registration with a per-version id (b822829)
- **release:** publish as draft, verify assets, then flag final (ec10d35)
- **release:** check out manifest scripts in the publish job (54bf4bd)
- **updater:** harden apply/rollback recovery, pipes and state directory after review (51da091)
- **sms:** treat 401/403 as retryable so an expired token doesn't cancel notifications (b09bccc)
- **sms:** no hot re-register on Subscribe events, continue batch after a failed notification, lock listener start/stop (486f4ea)
- **agent:** wait out long update intervals, swallow shutdown cancellation in retry delays, use AbsoluteUri (ea01f29)
- **tray:** dispose replaced tray icons; only treat missing service as stopped (4e96e05)
- **tray,ci:** graceful service stop, no notification spam, GDI leak, release script injection, silent uninstall keeps config (b6ecaa8)
- **agent:** keep polling after auth errors, fix backoff, tolerate renewal blips, guard MQTT token and delays (b5b542c)
- **sms:** retry on 429, harden status update, listener startup and shutdown (5139ff1)
- **deps:** align Dapper and Microsoft.Extensions.Http versions so restore succeeds (52a9fa0)

### 🔒 Security

- **updates:** add default signing key for manifest verification (742667c)

### ♻️ Refactoring

- **agent:** refactor school integration worker loop for clearer flow (ca6bedd)

### 📝 Documentation

- describe the independent Tray update track (80449b7)
- refresh documentation for review fixes, signed releases and updater (34437b1)
- **changelog:** add CHANGELOG.md with project release history (1433b0e)
- **updater:** operations guide; harden manifest download and control pipe limits (74d7255)
- add ApplyMode setting with Immediate as default to updater plan (ee9b6a2)
- add silent auto-updater implementation plan (0eb9bc4)
- **claude:** add CLAUDE.md with repository overview and usage instructions (2f3109d)

### 🛠️ Build

- **dotnet:** downgrade CI .NET SDK to 10.0 and adjust clean script (66d3a50)

## [4.0.2] - 2026-10-06

### ♻️ Refactoring

- **ConfigEditor.xaml:** Refactor SMS configuration section (5d1deba)

## [4.0.1] - 2026-09-14

### ♻️ Refactoring

- **TableChangeListener:** Improve TableChangeListener for better registration management (062f1c7)
- **SqlDependencyListener:** Refactor SqlDependencyListener for better registration management (fb958f6)
- **DatabaseConnectionCheck:** Improve database connection check (cac931c)
- Update service configuration to use delayed-auto start type (2a694a8)

## [4.0.0] - 2026-09-14

### ⚠️ BREAKING CHANGES

- **config:** store machine config as appsettings.json — an existing C:\ProgramData\Munywele\FeeSyncer\appsettings.Production.json

### 🐛 Bug fixes

- **tray:** test connection buttons against unsaved UI values (62f7429)
- **config:** prefer ProgramData machine settings when present (abe3f85)

### ♻️ Refactoring

- **tray:** keep shared blocks out of agent machine settings (a0c9d22)
- **config:** store machine config as appsettings.json (d2a3582)

## [3.3.1] - 2026-08-27

### 🐛 Bug fixes

- **updater:** skip submodules during fetch (4a1c3c4)

## [3.3.0] - 2026-08-26

### ✨ Features

- **agent:** add service runtime observability (354d044)
- **logging:** adopt structured Serilog output (274dd2d)

### 🐛 Bug fixes

- **agent:** honor local token expiry seconds (37005c0)

### ♻️ Refactoring

- **status:** replace internal strings with enums (2e1cdd5)

### 📝 Documentation

- **logging:** document structured service logs (2ac2cdc)

## [3.2.0] - 2026-08-25

### ✨ Features

- improve service management and diagnostics (d004275)

### 🐛 Bug fixes

- **diagnostics:** redact bearer tokens from failure bodies (b1bdff8)
- **agent:** expose gateway page validation reasons (61be77e)

### Other changes

- **tests:** streamline test workflow on push (23e3984)
- **workflows:** streamline CI/CD workflows (8cad359)

## [3.1.0] - 2026-08-25

### ✨ Features

- **tray:** add fee processor endpoint diagnostics (7075c76)

### 🐛 Bug fixes

- **agent:** unify service and console configuration (96b9218)
- **mqtt:** allow plaintext brokers outside development (0ea32fd)

### 🛠️ Build

- adjust clean publish output handling (d8ca1ea)
- **deps:** lock shared win-x64 dependencies (a3f967a)

## [3.0.0] - 2026-08-24

### ⚠️ BREAKING CHANGES

- **agent:** adopt recoverable snapshot protocol — The gateway contract now requires lease generations, asynchronous completion responses, canonical page uploads, and expected record counts sourced from paginator total values.
- **mqtt:** add persistent bidirectional sessions — Work notifications are generic wake hints and no longer require job or operation fields; brokers must permit the new events and presence topics.

### ✨ Features

- **agent:** report source totals before snapshot processing (cee0d30)
- **agent:** adopt recoverable snapshot protocol (a93cf32)
- **mqtt:** add persistent bidirectional sessions (c20fee7)

### 📝 Documentation

- **agent:** describe resilient gateway integration (2cdfd69)

### 🛠️ Build

- **deps:** update .NET packages (67a0a5c)

## [2.5.0] - 2026-08-23

### ✨ Features

- **agent:** log redacted student upload samples (252007d)

## [2.4.0] - 2026-08-23

### ✨ Features

- **logging:** configure service diagnostics (8b1a7e3)

### ♻️ Refactoring

- **tray:** expose logging in dedicated tab (8f513f7)

## [2.3.0] - 2026-08-20

### ✨ Features

- **updater:** configure automatic check interval (1af5cf1)

## [2.2.1] - 2026-08-20

### 🐛 Bug fixes

- **tray:** harden IIS login diagnostic (219c694)

## [2.2.0] - 2026-08-20

### ✨ Features

- **fee-processor:** build frontend during updates (8064d30)

### 🐛 Bug fixes

- **tray:** improve agent connectivity diagnostics (9d92796)

## [2.1.1] - 2026-08-20

### 🐛 Bug fixes

- **tray:** authenticate local API diagnostics (3ac7331)

### ♻️ Refactoring

- **tray:** colocate settings actions (ebd14c2)

## [2.1.0] - 2026-08-20

### ⚠️ BREAKING CHANGES

- **tray:** add system tray management app scaffold — Adds SmsNotificationService.Tray project (WPF, net10.0-windows)

### ✨ Features

- **updater:** fall back to GitHub releases (1f18a8d)
- **installer:** support tray-driven self-updates (c305d74)
- **updater:** add verified tray self-update (b0d206e)
- **tray:** improve control panel diagnostics (91bf565)
- **updater:** add public S3 release channel (44f9caa)
- **tray:** add about dialog and refresh documentation (3b48d62)
- **server:** read port from environment (2e4d32e)
- **tray:** support console runs and environment settings (0dc5c30)
- **tray:** add console monitor launch option (a7963bd)
- **agent:** configure WSS environments and diagnostics (db892fe)
- **tray:** add agent connectivity tests and token controls (4a95cd8)
- unify configuration and improve updater UX (90dfb6c)
- add robust fee processor updater (a372044)
- improve updater and installer lifecycle (e203d7c)
- add agent updater and centralized control panel (79d33e4)
- **installer:** automate school agent enrollment (1de4adf)
- **agent:** add LeaseRenewalSeconds to AgentOptions (b90410e)
- **agent:** renew long-running job leases (af09b9b)
- **agent:** add MQTT wake-up and health metrics (0eb5c4a)
- **tunnel:** forward HTTP requests through school tunnels (d0424da)
- **tunnel:** add relay and client skeleton (9dffc44)
- **agent:** map snapshot fields from school API (a7b54ca)
- **contracts:** add new properties to record types (b2fd1b9)
- **agent:** add MQTT wake-up subscription (315e333)
- **agent:** add embedded school integration worker (d78f38f)
- **installer:** add console monitor app alongside tray app (0b5cf05)
- add console monitor app and extract shared components (cf9f084)
- **tray:** add comprehensive file logging for crash diagnostics (21f26d6)
- **installer:** add framework-dependent installer (79cb927)
- **build:** add publish-framework.ps1 for non self-contained builds (eeaf8a0)
- **installer:** add option to start tray app after installation (3fb80ed)
- **shared:** extract common utilities to shared project (39bc14c)
- **installer:** grant Users group full control in icacls permissions (bc220e7)
- **tray:** add system tray management app scaffold (fe51729)
- **installer:** add Tray directory support for installation (a4fdf69)
- **installer:** add optional tray app installation (9c169b0)
- add WPF tray app for SmsNotificationService (324f06c)
- **config:** enhance config path resolution logic (061edc7)
- add PowerShell script for .NET project publishing (6df891a)
- add Test Connection button directly on DB page (7af53f4)
- add Test Connection button to wizard (56f45c4)
- add DB connectivity check in installer (a4cc3a1)
- log API error responses to description column (78cf8a3)
- **workflow:** enhance release PR generation with detailed notes (419d968)
- **workflow:** add label creation step for automated release PR (aa5709a)
- **workflow:** add Create Release PR workflow (d992258)
- **tests:** enhance code formatting check for clarity (80573cf)
- **tests:** refactor installer script validation process (37df3d7)
- **tests:** add dummy publish folder for installer validation (a0104af)
- **tests:** replace inline installer script validation with action (089b877)
- relax pending query to pick up re-queued notifications, add ResetNotificationAsync (da77d83)
- add log config values to installer JSON output (dcafa45)
- configurable log retention days and max file size with rotation (25fd824)
- auto-cleanup log files older than 7 days on startup (e7cad26)
- add 5-minute restart as first service recovery action (d42c8dc)
- set default values for server (127.0.0.1) and username (sa) (112358f)
- simplify DB config to separate server/database/username/password fields (489f09c)
- show config prompt during upgrade if existing config detected (6ef60bd)
- add 10s connection timeout to database connectivity check (a7150b7)
- add file logging to ProgramData logs directory with daily rotation (38d5f27)
- detect existing config on install and prompt to keep or update (5a72e6c)
- production-ready Inno Setup installer with upgrade support, config wizard, NTFS permissions, service recovery (ccb5ed0)
- add Inno Setup installer with wizard pages for config (de5d092)

### 🐛 Bug fixes

- **tray:** avoid missing about window icon (22d11e0)
- **agent:** isolate startup checks and honor git path (7b9da05)
- **tray:** resolve agent service executable path (745bdea)
- **ci:** correct release workflow indentation (0134f08)
- **ci:** correct workflow step indentation (5d57805)
- **agent:** report runtime version in heartbeat (6d4c69a)
- **agent:** improve snapshot upload diagnostics (39a5bb9)
- **agent:** select development settings on run (c6fc03f)
- **agent:** load settings from agent directory (47e56e3)
- **tray:** disable efficiency mode on ForceCreate for Server 2016 compatibility (c514ea5)
- **ci:** update verify artifacts step to list separate zips (b7014e5)
- **ci:** separate zip per component to avoid duplicate filename clashes (bcf8e53)
- **ci:** copy each installer explicitly instead of relying on bash glob (b15c02e)
- **ci:** use single glob for installer upload and add ISCC error handling (873a785)
- **ci:** include framework installer in upload-artifact path (6ca1f75)
- **config:** only read ProgramData config when environment is Production (3c878dc)
- **config:** load ProgramData config before app directory settings (1a338de)
- **shared:** build connection string without TrustServerCertificate spaces (2a9ec3c)
- **ci:** merge tray into publish subfolder before zipping (c0f8acf)
- **config:** load all config sources and log each one found (4526d62)
- **tray:** remove Encrypt dropdown, always use TrustServerCertificate (a81a3cc)
- **shared:** add TrustServerCertificate to BuildConnectionString (e6eec5c)
- **installer:** kill tray app process before uninstalling (f961cdf)
- **tray:** include Bearer token in API connection test (4c2daf5)
- **shared:** read connection string from SmsService.ConnectionString (d39808d)
- **tray:** replace token PasswordBox with TextBox for reliable toggle (f73308d)
- **tray:** parse all config fields from SmsService section (b616dbb)
- **installer:** exclude appsettings.Development.json from bundle (21605f1)
- **installer:** grant Users read+write on config directory and file (ce5687b)
- **installer:** use commonstartup and remove unused ExitCode variable (7e94985)
- **logging:** use FileShare.ReadWrite to prevent log sharing violations (d18f6be)
- include code/*.iss files in git (542a7d4)
- use custom page for DB inputs to ensure button visibility (39d869d)
- simplify DB connection test to use confirmation dialog (a47cdda)
- move DB connection test to install step (98148fb)
- move DB connection test to after API settings page (fa6caea)
- ensure installer requests UAC elevation (4ec8bfe)
- reduce log rotation checks and warn on missing Encrypt=True (d91b9b4)
- medium priority code quality improvements (5c6c69c)
- minor code quality improvements (087deba)
- replace Thread.Sleep with Task.Delay and fix async blocking (8b0e0d2)
- escape installer values and restrict config permissions (8497a97)
- move config validation before host build and add bounds checks (0fa3def)
- honor Retryable flag in NotificationProcessor (7bf3712)
- add description_json mapping to DapperMapper (67ef56f)
- **sms:** update description_json column in SQL update (0b76393)
- correct installer filename in release workflow and add artifact verification (fc2dd55)
- add periodic retry poller to catch notifications whose retry_after has passed (068f72c)
- simplify DbPage creation with PrevPageID chain and Add for all fields (ec26231)
- chain config prompt page before config input pages (3d7248c)
- create service with delayed-auto start directly in sc create (27735c0)
- move registry cleanup to final uninstall step (343a043)
- add registry fallback for service deletion on uninstall (090e593)
- verify service deletion on uninstall with retry and user warning (3baa571)
- use ExpandConstant for sc create binPath to ensure correct path resolution (db272ba)
- add RuntimeIdentifiers for RID-specific publish (2ac2065)
- PascalCase model mapping and SqlDependency query compliance (1140a9a)

### ♻️ Refactoring

- consolidate FeeSyncer project layout (733e2e9)
- move school tunnel to dedicated repository (6c6a463)
- **solution:** rename projects to FeeSyncer (02fe13d)
- **agent:** split school integration service (ea1b62e)
- move config from ProgramData to app directory (17ab15d)
- **service:** use Shared.ConfigPathResolver, remove duplicate (43e2682)
- **tray:** use Shared project for config, versioning, and status helpers (2fb8140)
- remove DB connection testing feature (b8c272b)
- combine API URL and token into single wizard page (6d1d272)
- split installer into modular files (57e913d)
- **logger:** use custom Lock class for synchronization (4ca3adb)
- **installer:** use define for copyright info (062217d)
- modularize Program.cs into extension methods (e7e6a1d)
- split Worker into TableChangeListener, RetryPoller, and shared NotificationProcessor (a91b575)
- **installer:** improve 64-bit, perms, svc handling (604a7f2)
- restructure project and apply SOLID principles (115b611)

### 📝 Documentation

- document self-update release channels (284d204)
- align public updater documentation (85b1e26)
- mark all known issues as resolved in PROJECT_SUMMARY.md (33a0ca8)
- add comprehensive project summary for agent handoff (fd43d75)
- update documentation for shared project, config location, and both installer variants (c37c16a)
- expand deployment & add tray app checklist (8481f88)
- add installer README with build and modular structure guide (0a18239)
- update checklist for DB connectivity check (0506822)
- mark all LOW priority items as completed (4f89ea1)
- update fix checklist with completed medium items (efd133a)
- update fix checklist with completed items (1913020)
- add codebase audit fix checklist (07bd3bb)
- add SmartScreen bypass instructions and description column (b54a938)
- add detailed plan for WPF tray companion app (6d10397)
- add env var config fallback and usage guide (dea89cc)
- overhaul README and deployment for prod usage (fdf17f9)
- update README with SOLID, tests, CI/CD, and project structure (dc11b0f)

### 🛠️ Build

- exclude local build output from projects (6919c23)
- enable NuGet lock files for reproducible builds (24060d0)

### Other changes

- Limit S3 uploads to specific artifact files (ae56946)
- **config:** simplify config editor initialization • Remove unnecessary properties and simplify the initialization process • Ensure that the TokenBox is populated with the correct authorization token value • Improve readability by reducing nesting in the if-else statement (6e8a842)
- **tests:** streamline test workflow with dependency caching (123e8ba)
- Update lewagon/wait-on-check-action action to v1.9.1 (7e4a988)
- Update dependency H.NotifyIcon.Wpf to 2.4.1 (4cf796d)
- 📝chore(session-context): add session context documentation (249e779)
- 📝chore(.gitignore): add Thumbs.db and *.trx to ignore list (9c0478f)
- 📝chore(tests): add test results file for SmsNotificationService.Tests (2149eec)
- CodeRabbit Generated Unit Tests: Generate Unit Tests for PR Changes (60c9b99)
- 📝 CodeRabbit Chat: Add Generated Unit Tests for PR Changes (151c055)
- 🔧fix(workflow): increase wait interval for check completion (c51fe54)
- 🔧fix(workflow): comment out pull_request paths-ignore section (6102d02)
- 🔧fix(workflow): revert push trigger and restore workflow_run for Tests (6b01c67)
- Remove unused SQL and ServiceController dependencies (1528a4e)
- Refactor NotificationRepository and SQL update logic (6ce6172)
- 🔧fix(workflow): restore workflow_run for Tests and remove push trigger (9427400)
- ✨feat(packages): add new dependencies for net10.0/win-x64 (c8459d1)
- 🧹fix(.gitignore): update patterns for publish directories (dab1e92)
- Add SqlClient & ServiceController deps for net10.0/win-x64 (0cd1ce1)
- Update .gitignore and solution for Tray project (8a02df1)
- tray app build, publish, and workflow checks (3bf9ede)
- Refactor config loading with centralized path resolver (421a1d8)
- 🔧fix(DapperMapper): remove redundant mapping for `description` (c7e6be5)
- 🔧fix(workflow): update check-name for validation step (af5c34e)
- 🔧refactor(services): remove unnecessary using directive for IConfiguration (ff16233)
- ✨feat(sms): enhance SMS sending logic with improved error handling and retry mechanism (5c8f39d)
- Suppress IDE1006 for NotificationStatus enum (5287076)
- Update ncipollo/release-action action to v1.21.0 (60e0d0b)
- Update dependency coverlet.collector to v10 (0366bbd)
- Update dependency FluentAssertions to v8 (b107ad7)
- Update actions/download-artifact action to v8 (1ee9d4e)
- Add installer validation step to tests.yml (1711817)
- Update workflow triggers to run only on main branch (f5603eb)
- Add multi-database migration guide for portability (6afb501)
- Enhance config loading and logging for production (64e854b)
- Update installer metadata and publisher information (2942c38)
- Update release workflow: use v5 and fix artifact paths (8311f7b)
- Copy installer exe to root and update artifact paths (003bf03)
- Refactor version handling in release workflow (205b1ec)
- Improve VERSION resolution logic in release.yml (134c934)
- Replace dotnet clean with rm -rf in release workflow (3db066a)
- Update VERSION resolution in release workflow (663b0aa)
- Improve version handling and debug steps in release workflow (9c2da7f)
- Add --version flag to display app version and exit (6e76be1)
- Add version verification step to release workflow (0bc8c68)
- Add debug outputs for versioning and installer steps (151f3bc)
- Update version handling in release workflow (70296f0)
- Update release workflow: artifact handling improvements (842e503)
- Update DefaultGroupName to use {#MyAppName} in installer (0a084d2)
- Update release workflow triggers for develop branch (f2f1f04)
- Refactor release workflow into tag, build, release jobs (90c3997)
- Update OutputDir path in installer.iss (87b4895)
- Update release workflow to trigger on develop branch (a242070)
- Remove CI workflow and simplify release process (53afcda)
- Update installer build step to use PowerShell on Windows (7a92f93)
- Downgrade GitHub Actions to v4 in CI workflows (e08e85d)
- Update workflow to trigger on workflow file changes (5ebdd19)
- Update release workflow for artifact zipping and installer (bdbb0c7)
- Refactor workflows for CI, Release, and Tests (8b6edf7)
- Add application icon to project configuration (38944a7)
- Update GitHub Actions to latest action versions (d36b929)
- Add renovate.json (03959ff)

## [1.0.0] - 2026-07-15

### ✨ Features

- initial commit (7898500)
