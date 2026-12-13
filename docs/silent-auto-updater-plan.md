# FeeSyncer Silent Auto-Updater: Implementation Plan

**Classification: IITA Internal Use**
**Status:** Design document, partly implemented on `develop`. The original proposal text below is kept as written (sections 0 to 11 describe the design and the decisions, and the "Current state" table in section 2 describes the code before implementation). See "Implementation status" for what exists today. PR #110 (branch `feature/updater-extras`) is not merged and is not reflected here.
**Scope:** `D:\dev\dotnet\sms-notification-service` (`develop`)

---

## 0. Summary

Add a SYSTEM-level **`FeeSyncer.Updater` Windows service** that checks, downloads and verifies new FeeSyncer versions unattended, **stages** them side by side (`versions\<ver>`, with a `current` junction that Servy points at), and **applies them with an immediate, drained, busy-gated restart of the services by default** (`ApplyMode=Immediate`); admins can instead choose apply-in-window or apply-at-next-restart (sections 3A, 3A.4a). The full installer is reserved for releases that change service registration. There is no UI and no logged-in user requirement. The Tray becomes a status display and a "check/update now" remote control that talks to the service, so it no longer needs UAC.

Because installers are unsigned and the manifest (`latest.json`) is unsigned, **the unattended path must not ship until the manifest is signed** with a pinned-key signature (ECDSA P-256). Today an attacker who could write to the S3 bucket or the GitHub release could get arbitrary code run as the logged-in admin, but only after a UAC prompt showing "Unknown publisher". A silent SYSTEM updater removes that human speed bump, so integrity must move into the protocol.

Key decisions to make before coding are in section 11.

### Implementation status (verified against `develop`)

| Phase | Shipped | Not built |
|---|---|---|
| 0 Spikes, decisions, signing in CI | Signing key pinned; `release.yml` signs `latest.json` (mandatory) and verifies it against the pinned key (`verify-pinned-signature.sh`); manifest schema 2 fields added additively; signed manifests are valid 30 days (the design text says 90) | Spikes S1-S11 (no disposable VM with Servy was available), so every Servy-related assumption is still unmeasured |
| 1 Shared manifest, verification, policy | `SignedUpdateManifest`, `ManifestSignatureVerifier`, `UpdatePolicy`, `UpdaterSettings`; the Tray manual flow (`UpdateChecker`) verifies the signature | A Servy-specific service-control implementation: `ScmServiceControl` drives both Servy and `sc.exe` services through the SCM |
| 2 Busy status | Busy-status pipes in Sms and Agent (`FeeSyncer.Status.<service>`), `BusyTracker`; Sms waits up to 30 s for in-flight sends on stop | Verification that the Agent drains on stop |
| 3 Layout and installer | Versioned layout and `current` junction in both installers, services registered against `current\`, `HKLM\SOFTWARE\Munywele\FeeSyncer` keys, flat-layout migration, CI smoke test | `/UNATTENDED` and `/RESULTFILE` switches |
| 4 Updater service and installer | `src/Updater`, `installer/updater.iss`, ACL-protected `Updates` directory, signed-manifest check, size and SHA-256 verified payload download, unpack into `versions\`, `pending.json`, `status.json` | `release-updater.yml` and `updater-v*` tags (the Updater installer is built by `release.yml`), resumable download, free-disk check, per-file hash list, Windows Event Log events |
| 5 Apply at restart and rollback | `AtRestart` mode (applies when the Updater next starts), health check, junction-flip rollback, quarantine, restart-intent marker | Servy hook or service-dependency ordering (S4/S7) |
| 6 Forced controlled restart | `Immediate`, `InWindow` and `AtRestart` modes, maintenance window, busy gate, `MaxPendingDays`, `urgent` | Full-installer path for `requiresInstaller` releases (skipped instead), Tray relaunch in user sessions, Add/Remove Programs version, updating the Updater itself |
| 7 Tray integration | Automatic Updates window with status, check now, update now, snooze, over the `FeeSyncer.Updater.Control` pipe | Elevated settings apply from the Tray (settings are edited in `updatersettings.json`); `UpdateChecker` does not defer to the service |
| 8 Rollout and docs | Operations guide ([silent-auto-updater.md](silent-auto-updater.md)), local test bench | Canary rollout, default-on for new installs (the Updater installer is run per machine) |

---

## 1. Goal and meaning of "silent"

### Goal
Keep every FeeSyncer install on a current, supported version without anyone visiting the machine, without interrupting SMS delivery or school sync/payment work, and with automatic recovery if an update goes wrong.

### "Silent" means
- No window, dialog, UAC prompt or balloon is *required*. The Tray may *show* status if a user happens to be logged in.
- Runs when **nobody is logged in** (school servers are typically left at the login screen). The Sms and Agent services already run as `LocalSystem` (`sc ... obj= LocalSystem`, delayed auto-start), so the updater must live at the same level.
- Installer runs with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` and never reboots the machine.
- Interrupts service work only inside a configured window, and only when idle.

### Who triggers it
| Trigger | Verdict |
|---|---|
| Tray (today's `UpdateChecker` in `TrayIcon.cs`) | **No.** Only runs while a user is logged in, is un-elevated, and is itself replaced during install. Keep as a UI only. |
| Scheduled task (SYSTEM, daily) | Viable, but poor at long-lived state (resume, post-install health watch, IPC with Tray) and harder to observe. |
| **Dedicated Windows service (SYSTEM)** | **Recommended.** Same hosting model as Sms/Agent (Servy with `sc.exe` fallback), restart-on-failure, owns state machine and health watch, offers a local IPC endpoint for the Tray. |
| Fold into `FeeSyncer.Agent` | **No.** The Agent is stopped by the installer during upgrade, is optional (not every site enrols), and mixing concerns means a bad Agent build can no longer fix itself. |

---

## 2. Current state (as read from the repo)

| Area | Today |
|---|---|
| Check | `Shared/UpdateChecker`: polls `https://s3.munywele.co.ke/fee-syncer/latest.json`, falls back to GitHub `releases/latest/download/latest.json`. Interval from `Tray:UpdateCheckInterval` (default `4h`) in the ProgramData `appsettings.json`. Hosted in the Tray. Raises `UpdateAvailable` (notification only). |
| Manifest | Unsigned JSON: `{version, publishedAt, installers:{selfContained,framework}:{url,sha256,size}}`. Generated twice in `release.yml` (GitHub + S3). `latest.json` on S3 is `no-cache`; versioned installers are `immutable`. |
| Trust | `TrustedUpdateSource`: https only, `.exe`, host allow-list (`s3.munywele.co.ke/fee-syncer/<ver>/` or `github.com/masgeek/sms-notification-service/releases/download/<tag>/`), GitHub redirect only to `release-assets.githubusercontent.com`. |
| Download | `UpdateDownloadService`: to `%LOCALAPPDATA%\Munywele\FeeSyncer\Updates\<ver>\<guid>\`, enforces declared size and SHA-256, holds a read lease on the file. **No resume**, max 1 GiB, 15 min timeout, no disk-space check. |
| Install (manual) | `UpdateCheckWindow`: user confirms an "Unknown publisher" warning, Tray launches installer with `Verb=runas` and `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SELFUPDATE=1 /RESTARTTRAY=1`, then shuts itself down. |
| Installer | Inno Setup, `PrivilegesRequired=admin`, `CloseApplications=force`, `RestartApplications=no`, `SetupLogging=yes`. `UpgradeMode` = either service exists. Upgrade: record whether each service was running, stop both (30 s wait, raises on failure), `EnsureService` (Servy or `sc.exe`), replace files, restart those that were running (raises if they fail to reach RUNNING), restart Tray via `ExecAsOriginalUser`. `DeinitializeSetup` restores prior running state if upgrade did not finish. Silent uninstall preserves ProgramData config/logs. |
| Gaps relevant here | (1) `ExecAsOriginalUser` assumes an interactive elevated user; wrong under SYSTEM/no session. (2) A failure after file replacement raises an error but **does not roll back files** (Inno only rolls back before `ssPostInstall`). (3) No busy signal from services. (4) `Tray` cannot write admin-only config, so the interval setting can't be a user setting that governs a SYSTEM service. (5) Nothing prevents installing an older version. |

Not read for this plan, to verify during Phase 0: `FeeProcessorGitUpdater` (Shared) and the fee-processor deploy helpers. They are a separate update mechanism, but the "busy" definition must include them.

---

## 3. Architecture options and recommendation

### Option A: Keep Tray-driven, add scheduling
Tray downloads and launches the installer with `runas`. Needs a logged-in admin at the console; UAC cannot be silent. **Rejected**: fails the "nobody logged in" requirement.

### Option B: Scheduled task (SYSTEM) running an updater CLI
Task Scheduler runs `FeeSyncer.Updater.exe --run-once` daily in the window. Simple, no new service. Weaknesses: no persistent state machine across the install (the installer replaces the updater's own binary), harder IPC for Tray status, awkward post-install health watch.

### Option C: `FeeSyncer.Updater` Windows service + one-shot SYSTEM task for the install step

> **Superseded for routine releases by section 3A** (staged payload, apply at restart). Option C remains the design for the *full-installer* path (3A.6). Servy is the service manager (installer falls back to `sc.exe` only if `servy-cli` is missing).
- **New project `src/Updater`** (Worker service, `FeeSyncer.Updater.exe`, installed into `{app}\Updater`), registered like the other services (Servy preferred, `sc.exe` fallback, `LocalSystem`, delayed-auto, restart-on-failure). `Shared` gains the manifest/verification/policy code; the Tray and Updater both use it.
- **The service never runs the installer as its own child.** The installer stops and replaces `FeeSyncer.Updater.exe` itself, and Servy may hold children in a job object that dies with the service. So the service writes `state.json` (phase = `Installing`), then starts the installer through a **one-shot scheduled task** (`schtasks /create /ru SYSTEM /sc once /st 00:00 /f` then `/run`, deleted after), which lives outside the service's process tree. An alternative with the same effect is a copy of a tiny `FeeSyncer.UpdateHelper.exe` launched with `CREATE_BREAKAWAY_FROM_JOB`. Decide in Phase 4 after testing Servy's behaviour.
- When the installer finishes it restarts the Updater service. On startup the service reads `state.json`; if phase is `Installing`/`Verifying` it resumes: compares installed version with target, runs the health check, and either marks success or rolls back. **The state machine is persisted, so a crash or reboot mid-update is recoverable.**
- **Tray <-> Updater IPC** over a named pipe with a restricted verb set (section 7). No UAC in the normal path.

### Installer invocation (elevated without UAC)
The service is already SYSTEM, so the installer is elevated with no prompt. Flags:

```
FeeSyncer-Setup-<ver>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /SP- /NOCANCEL
    /LOG="C:\ProgramData\Munywele\FeeSyncer\logs\update-<ver>.log"
    /UNATTENDED=1 /RESULTFILE="C:\ProgramData\Munywele\FeeSyncer\Updates\result.json"
```

Notes:
- `/CLOSEAPPLICATIONS` is already the effective behaviour via `CloseApplications=force`; passing it keeps the intent explicit. `/NORESTARTAPPLICATIONS` is **not** used because the Tray restart is handled by the service (below). Do not use `/FORCECLOSEAPPLICATIONS` as a separate flag (the script already forces).
- `/LOG` is the installer log; the existing `SetupLogging=yes` also writes a temp log.
- `/UNATTENDED=1` (new, parsed like `SELFUPDATE`) means: no `ExecAsOriginalUser`, no `--setup` tray launch, no wizard-page logic (silent skips them anyway), write the result file in `DeinitializeSetup` (version, exit stage, whether services reached RUNNING).
- Inno exit codes (0 ok, 1 init error, 2 user cancel, 3/4 fatal, 5 aborted, 6 killed, 7/8 prepare-to-install) are logged and stored in `state.json`.
- Existing `/SELFUPDATE=1 /RESTARTTRAY=1` stays for the manual Tray flow until Phase 6 removes the need.

### Restarting the Tray after an unattended update
SYSTEM has no "original user". After success, the Updater enumerates interactive sessions (`WTSEnumerateSessions`) and, **only if a Tray was running before the update**, relaunches it in each active session with `WTSQueryUserToken` + `CreateProcessAsUser` (`--updated`). If nobody is logged in, nothing is restarted; `{commonstartup}` starts the Tray at next logon (already configured).

### Flavors
The Updater must pick the same flavor as the installed build (`InstallerFlavorDetector` in the Tray today). Move detection to `Shared` and persist it in `state.json` at install time. A framework-dependent site must skip any release whose manifest declares a runtime major the machine lacks (`requiresRuntime`).

### Bootstrap caveat
Machines running versions older than the first updater-capable release must be upgraded **once** by the existing manual Tray flow (UAC). From then on, updates are silent.

---

## 3A. Revised design: staged, near-hot update with apply-at-restart (supersedes Option C's install step)

Decision after review: do **not** run the full Inno installer for routine releases. Stage a signed payload, then swap it in at a restart. The full installer remains for releases that change service registration, the installer itself, or Servy settings (`requiresInstaller: true` in the signed manifest).

### 3A.1 Layout
```
{app}\                       (FeeSyncer-installer-owned: bootstrap, uninstall)
{app}\versions\<ver>\        (service\, agent\, tray\, console\ payload, one directory per version)
{app}\current  ->  versions\<ver>      (directory junction; the only thing Servy points at)
```
Servy registers Sms and Agent once with `--path` and `--startupDir` under `{app}\current\...`. A version change is a junction flip, not a re-registration. The `sc.exe` fallback uses the same stable paths.
The Updater is **not** part of the FeeSyncer layout or installer: it has its own installer, directory and version (section 3B).

### 3A.2 Stage (no downtime, anytime)
1. Fetch and verify the signed manifest (section 4), apply policy (channel, pin, rollout bucket, downgrade, `paused`, `blockedVersions`).
2. Download the signed **payload zip** (hash + size from the manifest) with resume into the ACL-protected `ProgramData\...\Updates\`.
3. Unpack into `versions\<ver>.staging`, re-verify per-file hashes listed in the manifest, then rename to `versions\<ver>` and write `pending.json` (`{target, stagedAt, from}`).
4. Services keep running the old version. Nothing is locked.

### 3A.3 Apply (at a restart)
**Triggers:** (a) any natural restart (reboot, manual restart, Servy/SCM recovery restart), or (b) a **forced controlled restart** (3A.4).
**Mechanism:** before Sms/Agent start, the pending swap is applied atomically for **both** services at once (one `current` junction, so no version skew between them):
- Preferred: Servy pre-launch hook, if it exists (spike S4).
- Otherwise: Sms and Agent get a service dependency on `FeeSyncer.Updater`, which applies the swap on its own start, before they start. A restart of a single service after a quiet period would not re-run it; for that case the Updater also watches for `pending.json` and applies at the next service stop (spike S4 decides).
**Steps:** verify `pending.json` and the staged directory hashes -> write `apply.json` (attempt counter, `from`, `to`) -> flip junction (`rmdir` + `mklink /J`, in a short-lived stopped state) -> start services -> health check (3A.5).
Planned restarts are marked with a `restart-intent` file so the health check and the crash-loop counter never treat them as crashes.

### 3A.4 Forced apply (bounded delay)
If a staged update has been pending longer than `Updater:MaxPendingDays` (default 7) or the manifest says `urgent`, the Updater performs a controlled restart inside the maintenance window:
1. busy gate (section 5): both services idle twice, 30 s apart; otherwise defer 10 min, bounded by the window end;
2. drain: `servy-cli stop` / `sc stop` (service drains in-flight work on stop; prerequisite P3);
3. apply swap, start Sms then Agent, health check.
The Updater drives the restart (`servy-cli` or `sc`, through one service-control abstraction in `Shared` with a Servy and an `sc.exe` implementation). A service that drains and exits non-zero (Servy restarts it) is only a fallback for a stuck service or a down Updater.

### 3A.4a Apply mode setting: immediate restart after staging
`Updater:ApplyMode` (admin policy, `updatersettings.json` or HKLM policy key; also settable per site by the installer parameter `/APPLYMODE=`):

| Mode | Behaviour | Default |
|---|---|---|
| `AtRestart` | Stage only; swap at the next natural restart; forced controlled restart in the window after `MaxPendingDays` (3A.4). | |
| `InWindow` | Stage, then restart in the next maintenance window (do not wait for `MaxPendingDays`). | |
| `Immediate` | As soon as the update is staged and verified, run the controlled restart right away, outside the window. | **Yes (decided)** |

`Immediate` is the **default** mode. Consequences: the maintenance window (`01:00-05:00`) and `MaxPendingDays` apply only to `InWindow`/`AtRestart`; the busy gate, drain, rollout percentage, health check and rollback are the safety net, so they are mandatory before `Immediate` can be enabled (Phases 2 and 5 before Phase 6). Admins who want updates only in a window or only at restarts set `ApplyMode` explicitly.

`Immediate` rules:
- Restarts the **FeeSyncer services only** (Sms then Agent, one `current` junction flip). It never reboots the machine (`/NORESTART` semantics are kept).
- It still obeys the **busy gate and drain** (3A.4): if either service is busy it retries every 2 minutes (bounded by `Updater:ImmediateMaxWait`, default 30 minutes, with jitter) and then falls back to `AtRestart` behaviour for that release rather than interrupting work. `urgent` releases may extend the wait but never skip the gate.
- Same health check and automatic junction-flip rollback (3A.5); a failed `Immediate` apply quarantines the version as usual.
- The Tray "Update now" button is equivalent to a one-off `Immediate` for the staged version.
- Rollout interplay: `Immediate` applies only after the machine's `rolloutPercent` bucket admits the version, so a staged rollout still limits how many sites restart at once.
- Visible in `status.json` and the Event Log: "applying immediately (mode Immediate)".

### 3A.5 Health check and automatic rollback (junction flip)
After every apply, whether natural or forced, for 5 minutes (configurable): services that were running are RUNNING with a stable PID and no unplanned restarts, report the target version on their status pipe, and show a recent heartbeat.
If it fails, or `apply.json` shows N starts in M minutes (default 3 in 10) without reaching healthy: flip the junction back to `from`, restart, quarantine `to`, write the result to `status.json` and the Windows Event Log. Rollback is unattended, which matters because most natural applies happen at an unwatched reboot. Keep the previous version directory until the next version is confirmed healthy, then keep only N-1.

### 3A.6 What remains for the full installer
Service registration or Servy option changes, new service, new Inno `[Files]` outside `versions\`, runtime changes for framework-dependent installs. Use the unattended installer path described in Option C (one-shot SYSTEM task, `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /SP- /NOCANCEL /LOG /UNATTENDED=1 /RESULTFILE`), still inside the window and behind the busy gate.

### 3A.7 Known gaps to handle
- **Add/Remove Programs version** (done): Inno writes `DisplayVersion`/`DisplayName` once. After a healthy apply, a rollback, and at Updater start, the Updater rewrites them under both installers' `{AppId}_is1` uninstall keys (64- and 32-bit views, preserving the "(Framework)" suffix) and refreshes `HKLM\SOFTWARE\Munywele\FeeSyncer\InstalledVersion`. Registry failures are logged and never fail or roll back an update (`Shared/Updates/InstallRegistration.cs`).
- **Tray:** restart it in active sessions after a healthy apply only if it was running (`WTSQueryUserToken` + `CreateProcessAsUser`); at a natural reboot it starts via `{commonstartup}`.
- **Payload release artifacts:** `release.yml` additionally publishes a payload zip and per-file hash list, covered by the signed manifest.
- **Config compatibility** across one version (expand/contract) still applies, so rollback by junction flip is safe.

### 3A.8 Phase 0 spike checklist (do on a disposable test VM before Phase 4; results recorded in this document)
Servy and drain behaviour are assumptions until measured. Each spike has a pass condition and a fallback.

| # | Question | How to test | Pass | If it fails |
|---|---|---|---|---|
| S1 | Does a **planned** restart count toward Servy `--maxRestartAttempts=3`, and does the count reset after a stable period? | Register a dummy service like Sms with the real Servy flags; exit non-zero 4x with gaps of 10 s, then 2x after 10 min | Planned restarts do not exhaust attempts, or the counter resets | Updater-driven `stop`/`start` only (no self-exit); raise/disable the limit for the update case |
| S2 | Does the **health heartbeat** (`--enableHealth --heartbeatInterval=10 --maxFailedChecks=3`) kill a service that is draining on stop? | Make the dummy delay shutdown 60 s while draining | No force-kill during drain | Lengthen heartbeat/`maxFailedChecks`, or report healthy while draining; check for a pre-stop hook |
| S3 | **Stop timeout:** how long does Servy wait before force-killing, and is it configurable? | Drain for 15, 30, 60, 120 s | Configurable (>= our worst-case drain) | Cap drain time in the services; flag long batches as busy instead |
| S4 | Does Servy have **pre-launch / pre-stop hooks**, and do they run as SYSTEM before the child starts? | Check `servy-cli install --help` and run a hook that writes a file | Hook runs before launch, can block start | Use service dependency on `FeeSyncer.Updater` plus apply-at-stop |
| S5 | Does Servy resolve a **junction** in `--path`/`--startupDir`, and does flipping it while stopped take effect on next start? | Register against `current`, flip, restart, print the running exe path/version | Starts the flipped version, no path caching | Re-point with `servy-cli` on each apply (`sc config`-equivalent) or use a launcher exe |
| S6 | Does **Servy's own `servy-cli stop/start/restart`** (vs `sc stop/start`) behave identically, including return codes and waiting? | Compare both against the dummy | Equivalent, deterministic | Standardise on `sc.exe` for control, Servy only for registration |
| S7 | Does an **Updater service dependency** order startup (Sms/Agent wait for Updater) under delayed-auto start, and not block when the Updater is disabled or broken? | `sc config <svc> depend=FeeSyncer.Updater`; stop/disable the Updater | Dependents still start when the Updater is disabled | Drop the dependency; use hook (S4) or apply-at-stop |
| S8 | Do **Sms and Agent drain on SCM stop** (in-flight batch, payment, fee-processor job) within the stop timeout, with no duplicate sends? | Stop mid-batch against a test DB/mock; count sends | Zero lost, zero duplicate | Implement graceful `StopAsync` drain first (Phase 3); busy gate as a backstop |
| S9 | **File locks:** can `versions\<new>` be created and written, and `current` flipped, while the old version runs, including antivirus interference? | Unpack alongside a running service; flip while stopped | No locks on the new directory; flip succeeds | Retry with backoff; AV exclusion guidance |
| S10 | Does the **Tray/Console** hold locks in `current\tray` that block the flip? | Run Tray, flip | Tray runs from the versioned path and does not block | Tray launched from a copy, or closed/restarted by the Updater before the flip |
| S11 | Can a **SYSTEM scheduled task** replace the Updater service? Measure: (a) an *At startup* trigger vs delayed-auto service start ordering over 20 reboots, (b) does it fire on a single-service restart (it will not), (c) a 1-minute repetition trigger for the 5-minute health watch, (d) task survives replacement of its own exe, (e) Tray request path via a restricted drop folder, (f) detection when the task is disabled or deleted | Register a task under SYSTEM with startup, daily-in-window and repetition triggers; log timestamps against Sms/Agent start times; flip a junction from the task | Startup task wins the race in 20/20 boots, or S4 gives a pre-launch hook so ordering does not depend on it; health watch and drop-folder control work; tampering is detectable | Keep the Updater service (decision gate G1 below) |


### 3A.9 Decision gate G1: scheduled task vs Updater service
**Outcome (decided): Updater service**, because Tray "Update now"/Snooze is a hard requirement. The analysis below is kept for the record; S11 is now informational.

Decide at the end of Phase 0, from S4, S7 and S11, and record the outcome here. The staging layout, signed manifest, junction rollback, busy gate and drain are identical in both; only the host process differs.

| Criterion | Scheduled task (SYSTEM) | Updater service |
|---|---|---|
| Always-on process / memory | None | One small process |
| Survives replacing its own binary | Yes (fresh launch each run) | Needs a stable service binary, replaced only by the full installer |
| Apply-at-start ordering | Needs S4 hook, or S11a startup race to be reliable | Dependency or hook (S7/S4) |
| Single-service restart applies pending swap | Only with the S4 hook | Yes, if it watches `pending.json` or via hook |
| Post-apply health watch | Repetition trigger, clumsy | Natural |
| Tray control and status | Status file; control via drop folder | Named pipe with a verb allow-list |
| Tamper visibility | Task can be disabled silently (detect and report) | Service state and recovery visible in SCM |
| Install and uninstall footprint | Task XML | Servy/`sc` registration (already done for Sms and Agent) |

**Rule:**
- If **S4 passes** (Servy pre-launch hook) **and S11 (a-f) passes**, choose the **scheduled task** (less to run and maintain); the hook does the swap.
- If **S4 fails**, or **S11a fails** (startup ordering unreliable), choose the **Updater service**.
- If both are viable, prefer the task for **simplicity** unless Tray control (Update now, Snooze) is a hard requirement, in which case choose the service.
Phases 4-7 are written for the service; if G1 selects the task, Phase 4 builds the same `src/Updater` binary with a `--run` entry point and task XML in the installer instead of a service registration, and Phase 7 uses the drop-folder control path.


## 3B. Decision: the Updater has its own installer, version and release

**Decided by the product owner:** `FeeSyncer.Updater` is installed by a **separate installer** (`FeeSyncer-Updater-Setup-<ver>.exe`) with its own Inno `AppId`, version number, install directory and uninstall entry. It is no longer part of the FeeSyncer installer's `[Files]`, and the FeeSyncer installer never stops, replaces or uninstalls it. This supersedes earlier statements that the Updater binary is "installed into `{app}\Updater`" or "replaced only by the FeeSyncer full installer".

### 3B.1 Layout and discovery
- Updater: `{autopf}\FeeSyncer Updater\` (its own files, Servy registration `FeeSyncer.Updater`, `LocalSystem`, delayed-auto). State and logs stay in `ProgramData\Munywele\FeeSyncer\` (`Updates\`, `updatersettings.json`, `logs\updater-*.log`) so a reinstall of either piece keeps them.
- FeeSyncer installer writes `HKLM\SOFTWARE\Munywele\FeeSyncer` (`InstallPath`, `LayoutVersion`, `Flavor`, `InstalledVersion`); the Updater reads these instead of guessing paths. Updater installer writes `HKLM\SOFTWARE\Munywele\FeeSyncerUpdater` (`Version`). An app uninstall removes only its own key; the Updater then idles ("no FeeSyncer installed").
- Neither installer depends on the other being present. Install order is free.

### 3B.2 Contracts between the two products (the cost of separation, so version them)
| Contract | Rule |
|---|---|
| Manifest schema | `schema` number in the signed manifest; Updater refuses schemas newer than it understands and reports "updater too old". |
| Layout | `LayoutVersion` in the registry (versions\, `current` junction); Updater supports N and N-1. |
| Status pipes / busy lease | Versioned protocol field; Updater treats unknown or missing pipe as idle-with-warning. |
| `minUpdaterVersion` (in the app manifest) | App releases that need newer updater behaviour set it; the Updater updates itself first (3B.3) and then the app. |
| `minAppVersion` (in the updater manifest) | An updater release that needs a newer app layout declines to start applying until the app meets it. |

### 3B.3 Updating the Updater itself
- Separate signed manifest section, `updater: {version, url, sha256, size}`, in the same `latest.json` (same key, same verification) or a sibling `updater.json` (decide in Phase 1).
- A running service cannot replace itself, so it stages the Updater installer, then launches it through a **one-shot SYSTEM scheduled task** (outside the service's process tree) with the same unattended flags (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /SP- /NOCANCEL /LOG /UNATTENDED=1`). Its installer stops and replaces the Updater service and restarts it; on startup the Updater reads `state.json`, confirms its version, and resumes.
- Rollback for the Updater: previous Updater installer retained in `Updates\`; if the new Updater does not report healthy within 5 minutes the task re-runs the previous installer. The Updater is small and changes rarely, so this path is expected to be exercised seldom, which is why it needs its own CI smoke test.
- The Updater is **never** self-updated in the same operation as the app (one change at a time, Updater first).

### 3B.4 Bootstrap and distribution
- First deployment of the Updater: run its installer once per machine (manual, GPO/Intune, or documented in `docs/deployment.md`). It is tiny and has no wizard configuration beyond an optional `/AUTOUPDATE=0` and channel.
- Optionally the FeeSyncer installer may *offer* (never require) to launch the Updater installer if its registry key is absent, via a documented parameter; default off to keep the products independent.
- Machines already running FeeSyncer need no app change to get the Updater, except the one-time move to the versioned layout (Phase 3), which the full FeeSyncer installer performs.

### 3B.5 Release pipeline
- Separate tag series and workflow: `updater-v<ver>` -> `release-updater.yml` builds, tests and publishes `FeeSyncer-Updater-Setup-<ver>.exe` to GitHub Releases and S3 under `fee-syncer/updater/<ver>/`, and refreshes the signed updater manifest. The app's `release.yml` is unchanged except for manifest v2 fields and signing.
- Same signing key and same pinned-key list; key rotation affects both and is shipped Updater-first.
- Path filters: changes under `src/Updater/**` and the shared manifest/verification code trigger the updater pipeline; `Shared` changes used by both require both pipelines to build and pass tests.

### 3B.6 Effect on gate G1
A separately installed Updater makes the **service** option the natural choice (own installer registers a Servy service, its own pipe and state), and it neutralises the "task can be silently deleted" weakness only partly. G1 is therefore narrowed: choose the service unless Phase 0 shows no viable way to apply a swap before service start (S4/S7), in which case the task is still evaluated. The one-shot task in 3B.3 is used only to run the Updater's own installer.

### 3B.7 Costs accepted
A second installer, release workflow, version line and test matrix; a compatibility window between the two products (3B.2); one more thing to deploy on first rollout. Benefit: the Updater can repair or roll back a broken FeeSyncer release without being touched by it, and its change rate is very low.

---

## 4. Trust and security

### Threat
Anyone who can write the S3 bucket, the GitHub release, or intercept TLS to a mis-trusted host can currently replace `latest.json` and the installer together, so the SHA-256 in the manifest protects nothing against that attacker. With a SYSTEM updater that equals remote code execution on every school server.

### Options
| Option | What it gives | Cost / limits |
|---|---|---|
| **A. Authenticode-sign installers** (and binaries) | Standard Windows trust, SmartScreen/UAC publisher name, auditable | No certificate exists. Needs purchase or IITA/Azure-hosted signing (e.g., a managed signing service), key custody, CI integration. Authenticode alone doesn't pin *who*; we'd still need to pin the expected publisher thumbprint/subject. Slow to obtain. |
| **B. Signed manifest, pinned public key (recommended now)** | Authenticity and integrity of version, hash, size, URLs, channel, rollout flags and expiry, independent of where files are hosted. Works today with no purchase. | We own key custody and rotation. Installer exe itself remains unsigned (acceptable for a SYSTEM-launched silent install: no UAC, no SmartScreen, no Mark-of-the-Web on `HttpClient` downloads). |
| **C. Both** | Defence in depth, best end state | A is a longer-term, independent track. |

### Recommendation
Implement **B now**, keep the door open for **A** (the signed manifest can later add `authenticode: { subject, thumbprint }` and the Updater can additionally call `WinVerifyTrust` + check the pinned thumbprint).

Design for B:
- Algorithm: **ECDSA P-256 / SHA-256** (built into .NET; `VerifyData(bytes, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)` accepts `openssl dgst -sha256 -sign` output, so CI needs no custom tool). Ed25519 is not in the BCL.
- **Detached signature over the exact bytes of `latest.json`**, published as `latest.json.sig` next to it on both S3 and GitHub. No canonicalisation needed: verify first, parse second.
- **Public keys pinned in the Updater binary** (a list of 2: current + next, for rotation). Rotation = ship a release signed by the old key that adds the new key; later retire the old.
- Signed fields (manifest v2, additive, so existing clients that read `version`/`installers` keep working):
  - `schema: 2`, `sequence` (monotonic integer; replay/rollback defence), `issuedAt`, `expiresAt` (e.g., 90 days; stale manifests rejected, which also blunts freeze attacks),
  - `channel`, `paused` (kill switch), `minUpdaterVersion`, `minFromVersion` (force stepping-stone upgrades), `urgent` (may bypass the window, never the busy check), `rolloutPercent`, `requiresRuntime`, `blockedVersions[]`,
  - per-flavor `url`, `sha256`, `size`.
- Updater keeps `lastSeenSequence` and `lastInstalledVersion` and refuses lower sequence or lower/equal version (**downgrade protection**).
- Keep today's **host allow-list, https-only, redirect restrictions, size cap and SHA-256/size verification** unchanged; they are defence in depth, not replaced.
- Private key custody: generated offline, stored as a **protected GitHub Environment secret** with required reviewers (the signing step is the only consumer), plus an offline backup held by IITA. The key is never in the repo. A compromised GitHub account can still sign, which is why Authenticode with a hardware-backed or managed key remains the longer-term goal.
- Download directory: `C:\ProgramData\Munywele\FeeSyncer\Updates\` ACL'd to `SYSTEM` + `Administrators` only (the Tray's `%LOCALAPPDATA%` location is user-writable and unsafe to execute from as SYSTEM). Re-hash immediately before launch.
- The Tray's manual flow also starts verifying the signature (Phase 1), improving today's path.

**Must be decided before implementation:** see section 11, questions 1 and 2.

---

## 5. Safety

### Update window and policy
- `Updater:Window` local time, default `01:00-05:00` (cross-midnight and DST-safe, computed in local time with the system clock). `Updater:AllowedDays` optional.
- Download may happen any time (bandwidth-light, resumable); **install only inside the window**. `urgent: true` in the signed manifest bypasses the window but **never** the busy gate.
- Maximum deferral: log a prominent warning after N days of no install opportunity; never force.

### Version pinning and channels
- `Updater:Channel` = `stable` (default) | `beta`. Manifest v2 carries `channels.{stable,beta}`. Existing root `installers` remains the stable pointer for old clients.
- `Updater:PinnedVersion` (exact) or `Updater:MaxVersion` (ceiling): admin can hold a site on a version. `blockedVersions` (signed) lets IITA pull a bad release remotely.
- `paused: true` in the signed manifest is a remote kill switch for new installs.

### Staged rollout
Deterministic per-machine bucket: `bucket = SHA-256(machineGuid || version) mod 100`; install only if `bucket < rolloutPercent`. `machineGuid` from `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid` (read locally, never sent). IITA raises the percentage in the manifest as confidence grows; no server-side component is required.

### Skip-if-busy
The updater must not install while a unit of work could be lost or doubled.
- Each service exposes a **busy lease**: a small status record (`{busy, reason, since, version}`) served by a local named pipe (`FeeSyncer.Sms.Status`, `FeeSyncer.Agent.Status`), readable by the SYSTEM updater only.
  - Sms: busy while `NotificationProcessor` holds its batch semaphore (batch in flight).
  - Agent: busy during a student-sync upload, a payment completion, or a fee-processor job (including `FeeProcessorGitUpdater` deploys).
- Install proceeds only if both report idle **twice, 30 s apart**; otherwise defer 10 min, bounded by the window end. If a service is unreachable (not running, or an old build without the pipe), treat as idle but log it.
- Before stopping a service the installer already waits up to 30 s for STOPPED. **To verify in Phase 5:** that both services handle `SCM stop` by draining in-flight work (Sms has "no DB claim state", so a kill mid-batch can duplicate sends; see CLAUDE.md). If they do not drain on stop, add graceful-drain on `StopAsync` (a prerequisite, and valuable on its own).

### Rollback
> For routine (payload) updates rollback is a **junction flip back to the previous version** (3A.5). The layers below apply to the full-installer path.

Two layers:
1. **Pre-commit failures** (before `ssPostInstall`): Inno's own file rollback plus the existing `DeinitializeSetup` which restores the previous running state. Already works.
2. **Post-install failures** (services fail to start, or fail the health check): Inno does not undo files. So, before launching the installer, the Updater **snapshots `{app}`** (binaries only, excluding nothing under ProgramData) to `ProgramData\...\Updates\backup\<fromVersion>\`. On failure it stops services, restores the snapshot, re-registers services (`EnsureService` equivalent via the previous installer's logic is not available, so only restore files; service registration rarely changes, and if it did the previous installer fallback applies), restarts previously-running services, re-runs the health check, and records the failed version as **quarantined** locally. Fallback if the snapshot is missing or restore fails: re-download and silently run the *previous* version's installer (versioned URLs under `/fee-syncer/<ver>/` are immutable; manifest v2 lists `previous`).
   - Constraint to document: config/schema changes must be backward compatible for one version (expand/contract), otherwise rollback leaves old binaries reading new config.

### Health check
After an install the Updater requires, for **5 minutes (configurable)**:
- the services that were running before are RUNNING with **no restarts** (stable PID, no SCM recovery action),
- each service's status pipe reports the **target version** and a recent loop heartbeat (Sms: listener alive; Agent: sync loop alive; connectivity failures to external systems do **not** fail the check, since they are environmental),
- the Tray not required.
If any fail, rollback as above.

### Retry, backoff, quarantine
- Check/download failures: exponential backoff 5 min -> 6 h with +/-20% jitter (same shape as `NotificationProcessor`), manifest sources tried in order S3 then GitHub.
- Install failure: **max 2 attempts per version**, then quarantine that version until a newer one is published. Never loop reinstalling.

### Disk space and resume
- Require `3x installer size + current {app} size` free on the install and ProgramData drives before download and again before install; otherwise defer and log.
- Download to `<name>.partial` with **HTTP Range + `If-Range` (ETag)**; keep the existing redirect rules; on completion re-hash the full file (resume never weakens verification). Stale partials older than 7 days and installers of other versions are cleaned up. Keep size cap and timeouts.

---

## 6. Config and data preservation

- `{app}` is replaced; **`C:\ProgramData\Munywele\FeeSyncer\` (`appsettings.json`, `agentsettings.json`, logs, state) is never touched** by upgrade, and silent uninstall already preserves it (`UninstallSilent` -> keep). The updater adds `Updates\` and `updatersettings.json` beside them.
- Installer must keep not writing credentials or config on upgrade (current behaviour per `DoUpgrade`); `[Dirs]` creation stays gated by `ShouldCreateDataDirectories`.
- The backup snapshot copies binaries only and is purged after a successful health check (keep the latest one only).
- The Agent's enrolment token (`fsk_`) in `agentsettings.json` must stay untouched; add a test asserting the file hash is unchanged across the (installer-level) smoke test (section 9).
- Updater's own settings live in a **separate** `updatersettings.json` so Tray edits of `appsettings.json` and Updater policy do not race.

---

## 7. Tray <-> service interaction, settings, opt-out

### Why config needs care
The ProgramData config is admin-write only and the Tray is un-elevated, so the Tray cannot be the source of truth for *policy* (enable/disable, channel, window) for a SYSTEM service.

### Split
| Concern | Where | Who can change |
|---|---|---|
| Policy: `Enabled`, `Channel`, `Window`, `PinnedVersion`, `MaxVersion` | `ProgramData\...\updatersettings.json` (+ optional `HKLM\SOFTWARE\Policies\Munywele\FeeSyncer\Updater` for GPO/Intune; policy key wins) | Administrators. The Tray's settings page applies a change by launching `FeeSyncer.Tray.exe --apply-updater-settings <tempfile>` with `runas` (one UAC prompt, rare, user-initiated) or the admin edits the file. |
| Runtime commands: `Status`, `CheckNow`, `UpdateNow` (still obeys busy/window unless user confirms), `Snooze(duration, max 24h)` | Named pipe `FeeSyncer.Updater` ACL'd for `Authenticated Users` with **only these verbs**; no paths, URLs or versions accepted from the client; the service decides everything from the signed manifest | Any logged-in user |
| Status | `Updates\status.json` (world-readable) + pipe `Status` | Read-only |

### Admin opt-out
Precedence (highest first): HKLM policy key -> `updatersettings.json` -> installer parameter (`/AUTOUPDATE=0`, writes `Enabled=false`) -> default.
- `Enabled=false` -> service stays installed, checks status only, never downloads or installs; the Tray offers the existing manual (UAC) flow.
- Existing `Tray:UpdateCheckInterval` stays for the Tray's *notification* checks while the Updater is disabled; when the Updater is enabled the Tray defers to the service (single source of truth, no double polling).

### Tray changes
- `UpdateCheckWindow`: "Update now" sends `UpdateNow` to the service instead of download + `runas`; shows progress from `status.json`; keeps the manual fallback if the service is absent/disabled.
- `ControlPanel`/`ConfigEditor`: show updater state (idle, downloaded, scheduled for HH:mm, installing, last result), channel/window (read-only unless elevated), "Snooze 24 h".
- `App.xaml.cs` already handles `--updated`/`--update-failed`; reuse for the post-update toast.

---

## 8. Logging, telemetry, visibility

- **Log**: Serilog via `Shared/Logging`, category `[Updater]`, to `ProgramData\...\logs\updater-*.log` with the existing retention.
- **Installer log**: `logs\update-<ver>.log` (Inno `/LOG`), keep the last 5.
- **Windows Event Log**: events under a `FeeSyncer.Updater` source (extend `eventlog.iss`): update available, install started, succeeded, failed, rolled back, quarantined. This is what an IITA admin sees without opening files.
- **Status file** `Updates\status.json`: `{state, currentVersion, targetVersion, scheduledFor, lastCheck, lastResult:{version, outcome, at, reason}, quarantined[]}`; the Tray shows it and raises a toast on completion/failure if a user is logged in.
- **Remote telemetry**: none by default. Optional, opt-in later: the Agent (already enrolled) could include `{version, lastUpdateOutcome}` in its existing presence/event publication. Contains no PII and no credentials; requires a decision (question 8).
- No credentials, tokens or staff/PII data in logs. Log URLs without query strings.

---

## 9. Test strategy and CI

Rule: no live services, SQL, MQTT or network in unit tests (xUnit + Moq + FluentAssertions, per `tests/*`).

### Design for testability
All side effects behind small interfaces injected into the orchestrator: `IClock`, `IManifestSource`, `IFileSystem`/disk-space provider, `IServiceController`, `IInstallerLauncher`, `IStatusProbe` (busy/health), `IStateStore`, `ISignatureVerifier`. Orchestrator is a pure state machine over these.

### New `tests/Updater` (and additions to `tests/Sms`/`tests/Agent`/`tests/Tray`)
- **Signature**: valid; tampered manifest; wrong key; second pinned key (rotation); malformed DER; expired; lower `sequence`; known-answer vector generated by `openssl` in CI so the bash signing and .NET verification cannot drift.
- **Policy**: downgrade/equal version rejected; pinned/max version; channel selection; `blockedVersions`; `paused`; `minFromVersion`; flavor + `requiresRuntime`; rollout bucket determinism and distribution.
- **Window**: in/out, cross-midnight, DST spring/fall, `urgent` bypass, deferral cap.
- **Busy gate**: busy -> defer; idle twice -> proceed; unreachable -> proceed + log; window end while busy.
- **Download**: resume with `Range`/`If-Range` using a fake `HttpMessageHandler`; ETag change restarts; wrong size/hash; redirect rules (carry over existing tests); disk-space refusal; partial cleanup.
- **State machine**: every transition; crash/restart at each persisted phase resumes correctly; install failure -> rollback; two failures -> quarantine; success clears backup.
- **IPC**: verb allow-list; rejects unknown verbs/oversized payloads; `Snooze` capped.
- **Installer script** (the existing `TrayIconForceCreateTests` source-text pattern): assert `.iss` contains the `/UNATTENDED` handling, result-file write, updater service stop/start, and that uninstall keeps ProgramData when silent. Both top-level `.iss` files must stay in sync.
- **Sms/Agent**: busy-lease transitions; status pipe reports version and heartbeat; graceful drain on stop.

### CI changes (`.github/workflows`)
- `ci.yml`: add `tests/Updater` to the solution (`FeeSyncer.slnx`); keep `dotnet format --verify-no-changes`; regenerate lock files; compile both Inno installers with the new Updater folder in `build/` placeholders.
- `release.yml` (Phase 0/1): after generating `latest.json` for each target, **sign it** (`openssl dgst -sha256 -sign` from the protected environment secret), upload `latest.json` and `latest.json.sig` to **both** the GitHub release and S3 (with the same `no-cache` header on S3), emit manifest v2 fields (`sequence` = e.g. the run number or tag-derived monotonic value, `expiresAt`). Add a post-sign step that verifies the signature with the *public* key and fails the release if it does not verify.
- **Windows installer smoke test (Phase 2, on `windows-latest`, which runs as admin)**: install version N-1 silently, create a dummy config file, run installer N with the unattended flags, assert exit code 0, both services registered, config file hash unchanged, result file says success, then silent uninstall and assert ProgramData survives. Run on PRs touching `installer/**`, nightly otherwise.

---

## 10. Phased delivery (PR-sized)

Each phase is independently shippable and leaves the product working. Branch from `develop`.

| # | PR | Contents | Ships behaviour change? |
|---|---|---|---|
| 0 | **Spikes + decisions + signing in CI** | Run spikes S1-S11 (3A.8) on a test VM and record results in this doc; **take decision gate G1 (task vs service, 3A.9)**; record key/cert decision; generate key; `release.yml` emits `latest.json.sig` on S3 + GitHub; manifest v2 fields additive; CI verify step. | No |
| 1 | **Shared: manifest v2 + verification + policy** | `SignedManifest`, `ISignatureVerifier`, pinned keys, version/downgrade/channel/rollout/window policy with unit tests; service-control abstraction (Servy + `sc.exe` implementations); Tray manual flow verifies the signature. | Tray verifies |
| 2 | **Services: drain on stop, busy lease, status pipe** | Sms/Agent graceful drain, busy + version + heartbeat pipe, restart-intent marker; tests. | No (additive) |
| 3 | **FeeSyncer layout + installer** | Versioned layout and `current` junction, Servy registration against `current`, `/UNATTENDED` + `/RESULTFILE`, `HKLM\SOFTWARE\Munywele\FeeSyncer` discovery keys, `.iss` files in sync, Windows CI smoke test (install N-1, upgrade, config preserved). No Updater files in this installer. | New installs use the layout |
| 4 | **Updater service + its own installer: stage only** | `src/Updater`, `installer/updater.iss` (own `AppId`, version, uninstall), `release-updater.yml` and `updater-v*` tags, CI smoke test for install/upgrade/uninstall, protected ProgramData dir, resumable verified payload download, unpack and per-file hash check into `versions\`, `pending.json`, status.json, event log. Does not apply. | No |
| 5 | **Apply at restart + rollback** | Swap at start (hook or dependency per S4/S7), crash-loop counter, health check, junction-flip rollback, quarantine. Opt-in `Enabled=true`. | Opt-in updates at natural restarts |
| 6 | **Forced controlled restart** | Window, busy gate, `MaxPendingDays`, `urgent`, Updater-driven stop/swap/start, Tray relaunch in session, Add/Remove Programs version. Full-installer path for `requiresInstaller` releases. | Opt-in bounded-delay updates |
| 7 | **Tray integration** | Pipe client, `Update now`/`Snooze`, status UI, elevated apply-settings, `UpdateChecker` defers to service. | UI |
| 8 | **Rollout + docs** | Canary via `rolloutPercent`, runbook in `docs/deployment.md`, `PROJECT_SUMMARY.md`; default on for new installs, existing installs opt in. | Default on for new installs |

Existing installs (pre-layout) must be moved to the versioned layout once by the full installer (the manual Tray flow); updates are staged and silent from then on.

---

## 11. Risks, open questions

### Risks
| Risk | Mitigation |
|---|---|
| Bad release silently pushed to all sites | Staged rollout, `paused`/`blockedVersions` kill switch, health check + rollback, quarantine, canary phase. |
| Signing key compromise or loss | Two pinned keys + rotation procedure, protected environment secret with reviewers, offline backup; Authenticode as later independent layer. |
| Updater replaces itself mid-flight | State persisted; installer launched outside service tree; resume on restart; test crash at each phase. |
| Update during an SMS batch/payment | Busy lease + graceful drain; Sms duplicates on a hard kill are a known weakness (no DB claim state), so drain is a prerequisite. |
| Two products to version, release and test; contract drift between Updater and app | Section 3B.2 contracts (`schema`, `LayoutVersion`, `minUpdaterVersion`, `minAppVersion`), CI builds both pipelines when `Shared` changes. |
| Updater cannot update itself in place | Self-update via its own installer in a one-shot SYSTEM task, previous installer kept for rollback (3B.3). |
| Servy behaviour (restart limits, heartbeat during drain, stop timeout, hooks, junction paths) is assumed, not measured | Phase 0 spikes S1-S11 (3A.8) and gate G1 (3A.9) before any build; each has a fallback. |
| Updates apply only at restarts, so delay can be long | `MaxPendingDays` forced controlled restart in the window; `urgent` flag. |
| Version skew between Sms, Agent and Tray | One `current` junction flips both services together; contracts compatible across one version. |
| Unwatched bad apply at reboot | Start-attempt counter and automatic junction-flip rollback (3A.5). |
| Rollback cannot restore service registration or incompatible config | Expand/contract rule for config; fall back to previous installer; document. |
| Tray no longer shows UAC "Unknown publisher" warning | Signed manifest is the new gate; keep UI warning text in the manual path until Authenticode exists. |
| Old Tray/`runas` flow regresses | Kept until Phase 6 is proven; both paths covered by tests. |
| First updater-capable release must be installed manually | Communicate once; Phase 7 runbook. |

### Decisions recorded (product owner review)
| Topic | Decision |
|---|---|
| Signing | Signed manifest now (ECDSA P-256, pinned keys); Authenticode deferred. |
| Key custody | IITA IT holds the offline backup; signing only via a protected GitHub Environment with required reviewers. |
| Default | Enabled by default for **new installs**; existing installs opt in (Tray, GPO or `updatersettings.json`). |
| Window / forced restart | `01:00-05:00` local; forced controlled restart if staged for more than 7 days; `urgent` may apply in-window immediately. |
| Channels | `stable` + `beta`, plus `rolloutPercent`. |
| Busy rules | Fee-processor deploys, payment completion and in-flight SMS batches block an update; services must drain on stop. |
| Apply mode | `ApplyMode` setting added: **`Immediate` (default)**, `InWindow`, `AtRestart` (restarts services right after staging, still behind busy gate and drain; 3A.4a). |
| Telemetry | None for now (local logs, `status.json`, Event Log only). |
| Rollback | Keep N-1 version directory until the next version is healthy; junction flip. |
| Manifest | Single `latest.json` with a new `updater` section. |
| Updater distribution | Manual installer run per machine, documented in `docs/deployment.md`. |
| Task vs service (G1) | **Service.** Tray "Update now"/Snooze is a hard requirement (needs the named pipe); the scheduled task is used only to launch the Updater's own installer. S11 is retained as an informational spike only. |
| Spike environment | **No test VM yet: provisioning a disposable Windows VM with Servy and a test SQL Server or mock is a prerequisite for Phase 0 (spikes S1-S11).** |
| Console | Not answered; assumed untouched (revisit later). |

Remaining open: none blocking except the spike VM. Questions below are retained as history; those answered above are closed.

### Open questions for you
1. **Signing approach**: go with signed manifest (B) now and revisit Authenticode, or obtain a certificate first (A)? Is IITA able to provide a code-signing certificate or a managed signing service?
2. **Key custody**: who holds the offline backup of the manifest signing key, and are required reviewers on the release environment acceptable?
3. **Default**: should auto-update be **on by default for existing installs** after rollout, or opt-in per site? (Plan assumes on for new installs, opt-in for existing.)
4. **Default window** `01:00-05:00` local, and may `urgent` security releases bypass it?
5. **Channels**: is `stable`/`beta` enough, or do you want a per-site `canary` ring?
6. **Rollback depth**: is a one-version binary snapshot (plus previous-installer fallback) acceptable, given disk use of `{app}`?
7. **Busy definition**: confirm that fee-processor deploys (`FeeProcessorGitUpdater`) and payment completion must block an update, and that a hard-stop of the Sms service mid-batch is unacceptable.
8. **Telemetry**: allow the Agent to report `{version, last update outcome}` to the central gateway?
9. **Hosting**: can the S3 write credentials used by `release.yml` be scoped to put-only on `fee-syncer/`? (Reduces blast radius even with signing.)
10. **Max pending days:** is 7 days before a forced restart right, and may `urgent` releases restart inside the window immediately?
11. **Task vs service (G1):** any preference before the spikes, e.g. is Tray "Update now" a hard requirement?
12. **Spike environment:** is there a disposable VM with Servy and a test SQL Server/mock where S1-S11 can be run?
13. **Updater distribution:** manual run of the Updater installer per machine, GPO/Intune, or an optional FeeSyncer-installer prompt (3B.4)? Who owns deploying it?
14. **Updater manifest:** same `latest.json` (new `updater` section) or a sibling `updater.json`?
15. **Scope of `Console`**: should the Console app be a status client too, or leave it alone?

---

## Appendix: files expected to change

- New: `src/Updater/**`, `tests/Updater/**`, `installer/updater.iss` (+ `installer/code/updater-*.iss` if shared helpers are split), `.github/workflows/release-updater.yml`, `docs/silent-auto-updater-plan.md` (this file).
- `src/Shared`: `UpdateChecker`, `UpdateDownloadService`, `TrustedUpdateSource` (kept), new manifest/verification/policy/IPC types; flavor detection moved here.
- `src/Tray`: `UpdateCheckWindow`, `TrayIcon`, `ControlPanel`, `ConfigEditor`, `App.xaml.cs`.
- `src/Sms`, `src/Agent`: status pipe, busy lease, drain on stop.
- `installer/installer.iss`, `installer/installer-framework.iss`, `installer/code/{globals,install,services,eventlog,uninstall}.iss`.
- `.github/workflows/release.yml`, `.github/workflows/ci.yml`, `publish.ps1`, `publish-framework.ps1`, `FeeSyncer.slnx`, `Directory.Build.props` (version only via release).
