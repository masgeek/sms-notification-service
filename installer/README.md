# FeeSyncer Installer

The Inno Setup definitions package four applications and install two Windows
services. A third, separate installer installs the optional update service.

## Variants

| Script | Output | Runtime requirement |
|---|---|---|
| `installer.iss` | `FeeSyncer-Setup-<version>.exe` | None; application runtimes are bundled |
| `installer-framework.iss` | `FeeSyncer-Framework-Setup-<version>.exe` | .NET 10 Runtime and Desktop Runtime |
| `updater.iss` | `FeeSyncer-Updater-Setup-<version>.exe` | None for the self-contained `build/updater` publish; its own `AppId`, version and uninstall entry |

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

Services, shortcuts and the tray launch use `current\...`. The installer also
writes `InstallPath`, `InstalledVersion`, `Flavor` (`SelfContained` or
`Framework`) and `LayoutVersion` (`1`) under `HKLM\SOFTWARE\Munywele\FeeSyncer`;
the Updater installer relies only on that key.

Both `FeeSyncer.Sms` and `FeeSyncer.Agent` are installed under `LocalSystem` with
delayed-auto startup and are left stopped after a fresh install. When `servy-cli` is available, Servy is
the preferred service engine and provides process health recovery plus daily and
size-based stdout/stderr log rotation. If Servy is unavailable or installation
fails, the installer falls back to native `sc.exe` services with the existing
Windows recovery policy.

Configuration is application-managed, not installer-managed:

```text
C:\ProgramData\Munywele\FeeSyncer\appsettings.json
C:\ProgramData\Munywele\FeeSyncer\agentsettings.json
C:\ProgramData\Munywele\FeeSyncer\logs\
```

The installer never accepts enrollment codes or API credentials. When selected,
it launches `Tray\FeeSyncer.Tray.exe --setup` so the operator can configure and
enroll the services.

## Wizard Choices

- Install tray shortcuts and all-users Startup entry, selected by default
- Select the Console Monitor option, currently informational because binaries are always copied
- Launch the tray setup screen after installation, selected by default

Tray startup uses the all-users Startup folder. The old `HKCU\...\Run` approach
is not used by current installers.

## Self-Update

The tray downloads from the primary public S3 channel or its public GitHub
Releases fallback and launches the matching installer with `/SELFUPDATE=1` and
`/RESTARTTRAY=1` after verifying the manifest signature and the installer's
declared size and SHA-256 checksum. During an upgrade the installer:

1. Detects either existing FeeSyncer service.
2. Records which services are running.
3. Stops both services before replacing files.
4. Installs the new `versions\<version>` folder, then re-points `current` (an install from the old flat layout is migrated first, and its files are removed only afterwards).
5. Migrates native services to Servy when `servy-cli` is available.
6. Preserves ProgramData configuration and logs.
7. Restarts only services that were running before the update.
8. Relaunches the tray as the original user with `--updated` (or `--update-failed` if the upgrade did not complete).

The installers themselves are not Authenticode-signed, so Windows displays
**Unknown publisher** during elevation. The signed manifest, size and hash
checks run before the installer is launched.

## Structure

```text
installer/
|-- installer.iss
|-- installer-framework.iss
|-- updater.iss
|-- code/
|   |-- globals.iss
|   |-- utils.iss
|   |-- services.iss
|   |-- eventlog.iss
|   |-- wizard.iss
|   |-- install.iss
|   `-- uninstall.iss
`-- output/
```

Included Pascal files share one `[Code]` scope. Define dependencies before
dependents and do not place semicolon comment headers at the top of include
files; Inno Setup can report `BEGIN expected`.

## Build

```powershell
./publish.ps1
./publish-framework.ps1

& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer.iss
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\installer-framework.iss
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.2.3 installer\updater.iss
```

Expected publish inputs:

| Variant | Folders |
|---|---|
| Self-contained | `build/service`, `build/agent`, `build/tray`, `build/console` |
| Framework-dependent | `build/service-framework`, `build/agent-framework`, `build/tray-framework`, `build/console-framework` |
| Updater (`updater.iss`) | `build/updater` |

Silent switches: the FeeSyncer installers accept `/VERYSILENT /SUPPRESSMSGBOXES
/NORESTART`, plus `/SELFUPDATE=1`, `/RESTARTTRAY=1` and `/NOSTARTTRAY=1` (skip
launching the tray, used by the CI smoke test). The Updater installer accepts
`/APPLYMODE=Immediate|InWindow|AtRestart`, which writes
`updatersettings.json` only if it does not exist. CI compiles all three
installers against placeholder folders and runs
`scripts/ci-installer-smoke.ps1`, which installs, migrates a simulated flat
install and uninstalls.

## Uninstall

Uninstall stops and removes both services, removes the `current` junction first
(so nothing follows it into a version folder), terminates tray and console
processes, and removes the Event Log source and the `versions` folder. It asks
whether ProgramData configuration and logs should be preserved. Read that prompt
carefully because removing the data deletes credentials and operational logs. A
silent uninstall (`/VERYSILENT`) never removes them. The separate Updater
installer is uninstalled on its own.

See [Deployment Guide](../docs/deployment.md) for operator instructions.
