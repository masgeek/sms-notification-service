# Silent auto-updater: operations guide

IITA Internal Use

Design and rationale: [silent-auto-updater-plan.md](silent-auto-updater-plan.md). This guide covers what is built on `develop`, how to turn it on and what is still open. Source is authoritative if this differs. Anything not listed under "What is built" is planned, not shipped. PR #110 (branch `feature/updater-extras`) is not merged and nothing in it is described here.

## What is built

| Piece | Where |
|---|---|
| Signed manifest (schema 2), policy, verification | `src/Shared/Updates/` |
| Check, download, verify, stage; apply with drain, junction swap, health check, rollback | `UpdaterEngine`, `ApplyOrchestrator`, `VersionLayout` |
| Apply modes (`Immediate` default, `InWindow`, `AtRestart`) | `ApplyScheduler`, `UpdaterSettings` |
| `FeeSyncer.Updater` service (own project, own installer) | `src/Updater`, `installer/updater.iss` |
| Busy status pipes (Sms, Agent) read before any restart | `BusyStatus.cs`, `BusyTracker.cs` |
| Tray "Automatic Updates" window (status, check, update now, pause) | `src/Tray/UpdaterWindow.xaml` |
| CI: payload zips, schema-2 manifest, mandatory detached signature (also checked against the pinned key), draft-then-verify GitHub release, S3 publish, manual S3 retry | `.github/workflows/release.yml`, `publish-s3.yml`, `.github/scripts/` |
| Signing key pinned in the code; `UpdateChecker` (Tray manual flow) also rejects an unsigned or badly signed manifest | `UpdateSigningKeys.PinnedPublicKeys`, `src/Shared/UpdateChecker.cs` |
| Versioned layout in both FeeSyncer installers (`versions\<ver>` + `current` junction), `HKLM\SOFTWARE\Munywele\FeeSyncer` install contract, installer layout smoke test in CI | `installer/`, `scripts/ci-installer-smoke.ps1` |
| Local test bench (Debug builds only) | [silent-auto-updater-dev.md](silent-auto-updater-dev.md), `scripts/dev-updater.ps1` |

## What is NOT done yet

1. **Second signing key.** One production public key is pinned and signing is mandatory in CI, but no "next" key is pinned yet, so a rotation or a lost key would strand installed copies (see [update-signing-key.md](update-signing-key.md)).
2. **Versioned layout in the FeeSyncer installer (implemented, verified only in CI).** Both installers now put each release in `{app}\versions\<ver>` (service files at the root, then `Agent`, `Tray`, `Console`: the same shape as the old flat install, so the Tray, Console and config path logic is unchanged), point the `{app}\current` junction at it, register the services against `current\...`, and write `LayoutVersion=1`. An upgrade from the flat layout installs the new files first, switches the junction and services, and only then deletes the old flat files, so a failed upgrade can still restore the old services. CI compiles both installers and the `smoke-installer-layout` job installs, reinstalls, migrates a simulated flat install and uninstalls on a Windows runner. It has not been run against a real school server or with Servy installed. Known limits: Add/Remove Programs keeps the version the installer wrote (an Updater swap does not change it), and old version folders are pruned by the Updater at the next apply, not by the installer.
3. **Servy spikes S1-S11** from the plan (restart limits, heartbeat during drain, stop timeout, hooks, junction in `--path`). The code assumes `sc stop`/`start` through the SCM and a junction `current`; none of that has run against Servy.
4. **Updater self-update.** The `updater` section is published in `latest.json` but nothing applies it; install a new Updater with its installer.
5. **Windows service smoke test** of the Updater end to end on a VM.
6. **Planned in the design but not built:** a separate Updater release pipeline (`release-updater.yml`, `updater-v*` tags; the Updater installer is currently built by `release.yml` with the app version), resumable payload downloads and free-disk-space checks, Windows Event Log events, the unattended full-installer path for releases that set `requiresInstaller` (such releases are skipped by the Updater), relaunching the Tray in user sessions after an apply, updating the Add/Remove Programs version, and an installer `/AUTOUPDATE` switch.

## Turning it on (once 2-5 are done)

### Signing key (already generated and pinned)
A production public key is pinned in `UpdateSigningKeys.PinnedPublicKeys` and the `UPDATE_SIGNING_KEY` secret is required by the release job. Steps for generating a replacement or a second key, with storage, backup, rotation and leak response: [update-signing-key.md](update-signing-key.md). Short version:

```powershell
openssl ecparam -name prime256v1 -genkey -noout -out update-signing.pem
openssl pkey -in update-signing.pem -pubout -outform DER -out update-signing.pub.der
[Convert]::ToBase64String([IO.File]::ReadAllBytes("update-signing.pub.der"))   # this is the value to pin
```
- Store `update-signing.pem` as the `UPDATE_SIGNING_KEY` secret in a protected GitHub Environment with required reviewers. The offline backup is held by IITA IT. Never commit it.
- Put the base64 public key in `UpdateSigningKeys.PinnedPublicKeys`. Pin a second ("next") key before it is needed for rotation.
- The release job writes `latest.json.sig` next to `latest.json` on GitHub and S3, and fails if the signature does not verify against a pinned key. `.github/scripts/finalize-manifest.sh` signs with `openssl dgst -sha256 -sign`; `ManifestOpenSslInteropTests` guards that the C# verifier accepts that format.

### Install the Updater
Run `FeeSyncer-Updater-Setup-<version>.exe` on each machine (manual, per the decisions in the plan):
```powershell
.\FeeSyncer-Updater-Setup-1.2.3.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /APPLYMODE=Immediate
```
It registers the `FeeSyncer.Updater` service (Servy, `sc.exe` fallback) and creates `C:\ProgramData\Munywele\FeeSyncer\Updates` writable only by administrators and SYSTEM.

### Settings (`C:\ProgramData\Munywele\FeeSyncer\updatersettings.json`)
```json
{
  "enabled": true,
  "channel": "stable",
  "applyMode": "Immediate",
  "maintenanceWindow": "01:00-05:00",
  "maxPendingDays": 7,
  "immediateMaxWaitMinutes": 30,
  "checkIntervalMinutes": 360,
  "healthCheckMinutes": 5,
  "pinnedVersion": null,
  "maxVersion": null
}
```
- `Immediate` (default): restart the FeeSyncer services as soon as the update is staged, still behind the busy gate and drain. After `immediateMaxWaitMinutes` of busy services it falls back to `AtRestart` for that release.
- `InWindow`: apply in the maintenance window only.
- `AtRestart`: apply when the Updater next starts (a reboot or service restart), or after `maxPendingDays` inside the window.
- A machine is never rebooted.

## Safety behaviour
- Manifest and installer/payload hashes are verified; the manifest signature is mandatory for the Updater.
- Each signed manifest is valid for 30 days from signing (`expiresAt`). The Updater rejects an expired manifest ("The manifest has expired") until a new one is published by a release or by the Publish S3 workflow, which re-signs it.
- Expired, replayed (lower `sequence`), downgrade, paused, blocked and quarantined versions are refused. A rollout percentage limits how many machines get a release at once.
- Before a restart both services must report idle twice, 30 s apart; a running service that does not answer counts as busy.
- After a swap the Updater watches both services for the health window. On failure it flips `current` back, restarts, and quarantines the version.
- Status: `C:\ProgramData\Munywele\FeeSyncer\Updates\status.json`, logs `...\logs\` (`[Updater]` prefix), and the Tray window.
- Control from the Tray (check now, update now, pause) needs an administrator token; reading status does not. Pause is capped at 24 hours per request.

## Known limits
- `requiresRuntime` is not enforced: the Updater does not yet detect the installed .NET runtime, so a framework-flavor release that sets it is deferred. The release scripts do not emit it today.
- Tray control needs an elevated administrator token; a UAC-filtered admin Tray gets "Administrator rights are required".
- A service that is running but was started by a pre-updater build has no status pipe and counts as busy, so it is never restarted by the Updater.

## Troubleshooting
| Symptom | Check |
|---|---|
| "silent updates are disabled" | No public key is pinned in this build (not the case for official builds). |
| "The manifest has expired" / "No valid manifest" | The published manifest is older than its `expiresAt`, or its signature does not match the pinned key. Publish a new release, or run the Publish S3 workflow to re-sign it. |
| "must be reinstalled once with a versioned-layout installer" | The FeeSyncer installer has not migrated this machine (item 2 above). |
| Update never applies, status "waiting" | A service reports busy (Sms batch, sync job, payment, fee-processor deploy), or the machine is snoozed. |
| Version in "quarantine" | A previous apply failed its health check. The version is skipped until a newer release; delete the entry in `Updates\quarantine.json` to retry. |
