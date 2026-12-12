# Testing the Updater locally (dev mode)

IITA Internal Use. Debug builds only: every switch below is compiled out of Release builds.

No real services, signing key or production update host are needed. `scripts/dev-updater.ps1` builds a throwaway
install under `.dev-update/` (git-ignored), signs a local feed with a throwaway key, and runs the Updater against
simulated Sms/Agent services.

## Walkthrough

```powershell
./scripts/dev-updater.ps1 init                      # install 1.0.0, create the dev key
./scripts/dev-updater.ps1 publish -Version 2.0.0    # signed manifest + payload zip
./scripts/dev-updater.ps1 serve                     # terminal 1: http://127.0.0.1:8099
./scripts/dev-updater.ps1 run                       # terminal 2: the Updater (Ctrl+C to stop)
./scripts/dev-updater.ps1 status                    # any terminal
```

Expected: the Updater stages 2.0.0, waits for two idle probes 30 s apart, stops the simulated services, flips
`current` to 2.0.0, starts them, and confirms health for `healthCheckMinutes` (default 5, so allow about 6 minutes).
`status` then shows `current -> ...\versions\2.0.0`.

### Scenarios

| Scenario | How |
|---|---|
| Faster run | Put `{ "healthCheckMinutes": 1 }` in `.dev-update/state/updatersettings.json` |
| Rollback | `publish -Version 3.0.0`, restart `run -BadVersion 3.0.0`. The simulated service "crashes" 20 s after starting 3.0.0; the Updater rolls back to 2.0.0 and quarantines 3.0.0 |
| Busy gate | `busy -Mode on` makes both services report busy, so applying is deferred; `busy -Mode off` releases it |
| Other apply modes | Set `"applyMode": "InWindow"` or `"AtRestart"` in `updatersettings.json` |
| Tray window | Run the Tray from a Debug build; the "Automatic Updates" window shows `status.json` and, with the switches below, accepts Check now / Update now / Pause |
| Start over | `reset`, then `init` |

A published version must be newer than the installed one and each manifest needs a higher `sequence` than the last;
`publish` uses the current Unix time, so republishing always works.

## Switches (environment variables, Debug only)

`run` sets these for you.

| Variable | Effect |
|---|---|
| `FEESYNCER_DEV_STATE_DIR` | State, downloads and `updatersettings.json` live here instead of `ProgramData` |
| `FEESYNCER_DEV_UPDATE_KEY` | Base64 SPKI public key to trust instead of the pinned production keys |
| `FEESYNCER_DEV_MANIFEST_URL` | Manifest URL; the signature is read from `<url>.sig` |
| `FEESYNCER_DEV_TRUST_LOCALHOST` | Allow loopback download URLs |
| `FEESYNCER_DEV_LAYOUT` | `1` reports the versioned layout without the installer registry value |
| `FEESYNCER_DEV_FAKE_SERVICES` | `1` replaces the Windows services and status pipes with a simulator |
| `FEESYNCER_DEV_BAD_VERSION` | Release that the simulated services "crash" on |
| `FEESYNCER_DEV_ALLOW_CONTROL` | `1` lets a non-elevated shell use the control pipe |

## Not covered by this bench

Real Windows services and Servy, the installers, the CI signing step, and the production key. Those need a Windows
VM (plan spikes S1-S11).
