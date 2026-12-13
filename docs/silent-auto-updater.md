# Silent auto-updater: operations guide

IITA Internal Use

Design and rationale: [silent-auto-updater-plan.md](silent-auto-updater-plan.md). This guide covers what is built, how to turn it on and what is still open. Source is authoritative if this differs.

## What is built

| Piece | Where |
|---|---|
| Signed manifest (schema 2), policy, verification | `src/Shared/Updates/` |
| Check, download, verify, stage; apply with drain, junction swap, health check, rollback | `UpdaterEngine`, `ApplyOrchestrator`, `VersionLayout` |
| Apply modes (`Immediate` default, `InWindow`, `AtRestart`) | `ApplyScheduler`, `UpdaterSettings` |
| `FeeSyncer.Updater` service (own project, own installer) | `src/Updater`, `installer/updater.iss` |
| Busy status pipes (Sms, Agent) read before any restart | `BusyStatus.cs`, `BusyTracker.cs` |
| Tray "Automatic Updates" window (status, check, update now, pause) | `src/Tray/UpdaterWindow.xaml` |
| CI: payload zips, schema-2 manifest, detached signature | `.github/workflows/release.yml`, `.github/scripts/` |

## What is NOT done yet (the Updater stays inert until these are)

1. **Signing key.** No key exists. Until a public key is pinned in `UpdateSigningKeys.PinnedPublicKeys`, the Updater refuses to stage anything ("silent updates are disabled"). `UpdateChecker` (the Tray flow) keeps accepting unsigned manifests until then.
2. **Versioned layout in the FeeSyncer installer (implemented, verified only in CI).** Both installers now put each release in `{app}\versions\<ver>` (service files at the root, then `Agent`, `Tray`, `Console`: the same shape as the old flat install, so the Tray, Console and config path logic is unchanged), point the `{app}\current` junction at it, register the services against `current\...`, and write `LayoutVersion=1`. An upgrade from the flat layout installs the new files first, switches the junction and services, and only then deletes the old flat files, so a failed upgrade can still restore the old services. CI compiles both installers and the `smoke-installer-layout` job installs, reinstalls, migrates a simulated flat install and uninstalls on a Windows runner. It has not been run against a real school server or with Servy installed. Known limits: Add/Remove Programs keeps the version the installer wrote (an Updater swap does not change it), and old version folders are pruned by the Updater at the next apply, not by the installer.
3. **Servy spikes S1-S11** from the plan (restart limits, heartbeat during drain, stop timeout, hooks, junction in `--path`). The code assumes `sc stop`/`start` through the SCM and a junction `current`; none of that has run against Servy.
4. **Updater self-update.** The `updater` section is published in `latest.json` but nothing applies it; install a new Updater with its installer.
5. **Windows service smoke test** of the Updater end to end on a VM.

## Turning it on (once 1-3 are done)

### Generate and pin the signing key
Full step-by-step guide (storage, backup, rotation, leak response): [update-signing-key.md](update-signing-key.md). Short version:

```powershell
openssl ecparam -name prime256v1 -genkey -noout -out update-signing.pem
openssl pkey -in update-signing.pem -pubout -outform DER -out update-signing.pub.der
[Convert]::ToBase64String([IO.File]::ReadAllBytes("update-signing.pub.der"))   # this is the value to pin
```
- Store `update-signing.pem` as the `UPDATE_SIGNING_KEY` secret in a protected GitHub Environment with required reviewers. The offline backup is held by IITA IT. Never commit it.
- Put the base64 public key in `UpdateSigningKeys.PinnedPublicKeys`. Pin a second ("next") key before the first release for rotation.
- The release job then writes `latest.json.sig` next to `latest.json` on GitHub and S3. `.github/scripts/finalize-manifest.sh` signs with `openssl dgst -sha256 -sign`; `ManifestOpenSslInteropTests` guards that the C# verifier accepts that format.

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
  "localSourcePath": null,
  "mirrorPublishPath": null,
  "alertWebhookUrl": null,
  "pinnedVersion": null,
  "maxVersion": null
}
```
- `Immediate` (default): restart the FeeSyncer services as soon as the update is staged, still behind the busy gate and drain. After `immediateMaxWaitMinutes` of busy services it falls back to `AtRestart` for that release.
- `InWindow`: apply in the maintenance window only.
- `AtRestart`: apply when the Updater next starts (a reboot or service restart), or after `maxPendingDays` inside the window.
- A machine is never rebooted.

## Smaller downloads, shared updates, alerts and release notes

### Delta updates
Each release also publishes `FeeSyncer[-Framework]-Delta-<from>-to-<to>.zip` against the previous release, built by `.github/scripts/build-delta.ps1`. It carries only the new or changed files plus `delta.json`, which lists every file of the new version with its SHA-256.
- A machine on exactly `<from>` downloads the delta, copies its installed version folder, overlays the changed files, checks every listed hash and removes anything not listed. The result is the same as the full payload.
- A machine on any other version, a delta that is not much smaller than the full payload (under 20% saving), or any failure (hash, size, version pair, missing base) falls back to the full payload automatically.
- If the previous release has no payload zip, or the delta step fails, the release simply has no delta.

### Updating without the internet (LAN or USB)
- **`localSourcePath`**: a folder (local, USB or UNC share such as `\\school-server\FeeSyncerUpdates`) holding `latest.json`, `latest.json.sig` and `<version>\<payload zip>`. The Updater reads it before the internet. Its manifest must still verify against the pinned signing key, and the payload must match the signed size and SHA-256, so a tampered or stale share cannot install anything. A manifest on the share that has expired or has a lower `sequence` is refused like any other.
- **`mirrorPublishPath`**: after this machine downloads and verifies a payload, it copies the manifest, signature and payload into this folder (never replacing a newer manifest). Set it on one machine with internet; point the others' `localSourcePath` at the same share. A machine that seeds a mirror skips deltas so it always has the full payload to share.
- For a USB drive: seed a mirror folder on a connected machine, copy the folder to the drive, and set `localSourcePath` on the offline machine.
- The manifest is only valid for 30 days after release, so a mirror needs refreshing at least that often.

### Alerts
The Updater records a problem in `Updates\alerts.jsonl` (last 200) and in the log (`[Alert]`, which also reaches the Windows Event Log), and shows it in the Tray window under "Last problem". Alerts are raised for:
- `rollback`: an update failed its health check and was rolled back;
- `quarantined`: a version was skipped after 3 failed apply attempts;
- `check-failing`: 4 update checks in a row failed (about a day at the default interval); raised once per streak.

The Agent also relays the Updater's status, including the last alert, to the central gateway in its heartbeat using its own credentials (see "Updater status in the heartbeat" in `docs/school-integration.md`), so a machine's version and last problem are visible centrally without extra configuration.

Set `alertWebhookUrl` to an **https** URL to also receive each alert as a JSON POST: `{"text": "...", "machine", "kind", "version", "message", "at"}`. The `text` field makes it work with Slack-style incoming webhooks. Plain `http` URLs are ignored, and a failing webhook never blocks updates.

### Release notes
The release changelog (first 4000 characters) is published in the signed manifest. While an update is waiting, the Tray window shows it under "What's new". The existing Pause 1 hour / 24 hours buttons postpone the apply.

## Safety behaviour
- Manifest and installer/payload hashes are verified; the manifest signature is mandatory for the Updater.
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
| "silent updates are disabled" | No public key pinned in this build. |
| "must be reinstalled once with a versioned-layout installer" | The FeeSyncer installer has not migrated this machine (item 2 above). |
| Update never applies, status "waiting" | A service reports busy (Sms batch, sync job, payment, fee-processor deploy), or the machine is snoozed. |
| Version in "quarantine" | A previous apply failed its health check. The version is skipped until a newer release; delete the entry in `Updates\quarantine.json` to retry. |
