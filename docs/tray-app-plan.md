# Tray Application Reference

This file replaces the original implementation proposal. The tray application
is implemented under `src/Tray` with reusable support in `src/Shared`.

## Current Features

- Generated green/red/yellow service-state tray icon
- Combined Control Panel for SMS and Agent services
- Start, stop, restart, install, uninstall, and console launch actions
- SMS status details and connection validation
- Shared log viewer with filtering and clipboard export
- Manual SMS row insertion
- SMS and Agent configuration editor
- Agent enrollment and MQTT diagnostics
- Fee Processor updater settings and immediate deployment execution
- Public S3 release notifications with GitHub Releases fallback, gated on a valid manifest signature
- Automatic Updates window for the optional `FeeSyncer.Updater` service
- About dialog from the Control Panel and tray context menu

## Navigation

Left-click and double-click open the Control Panel. The tray menu contains:

1. Open Control Panel
2. Status Details
3. View Logs
4. Launch Console Monitor
5. Send Notification
6. Validate Connections
7. Settings
8. SMS start, stop, and restart
9. Check for Updates
10. Automatic Updates
11. About FeeSyncer
12. Exit

Agent service controls are in the Control Panel. **Exit** terminates the tray;
closing or minimizing the Control Panel hides it.

## Main Files

```text
src/Tray/
|-- App.xaml
|-- TrayIcon.cs
|-- ControlPanel.xaml
|-- StatusWindow.xaml
|-- LogViewer.xaml
|-- SendNotificationDialog.xaml
|-- ConfigEditor.xaml
|-- AboutWindow.xaml
|-- UpdateCheckWindow.xaml
|-- UpdaterWindow.xaml
|-- InstallerFlavorDetector.cs
`-- FeeSyncer.Tray.csproj
```

`ServiceMonitor`, `UpdateChecker`, `ConnectionValidator`, `ConfigPathResolver`,
and related utilities live in `src/Shared`; the updater engine, manifest, and
pipe clients are in `src/Shared/Updates`.

## Production Data

```text
C:\ProgramData\Munywele\FeeSyncer\appsettings.json
C:\ProgramData\Munywele\FeeSyncer\agentsettings.json
C:\ProgramData\Munywele\FeeSyncer\logs\
```

The editor saves credentials as plain JSON. Password controls mask display only;
they do not encrypt stored values.

## Behavior Notes

- The background tray icon monitors SMS; the Control Panel queries both services.
- Displayed uptime is time since the monitor observed the current state.
- Scheduled checks use the interval configured under **SMS Service > Tray behavior** (default four hours), read the public Munywele S3 update manifest, and fall back to the public GitHub release manifest if S3 is unavailable or invalid. A manifest is accepted only with a `latest.json.sig` that verifies against the pinned key.
- Manual update checks from either the Control Panel or tray menu open a blocking progress dialog with installed/latest versions, S3 source, cancellation, detailed outcomes, and an installer download when an update exists.
- **Download and Install** validates HTTPS origin, exact size, and SHA-256 before launching the matching elevated installer and shutting down the tray.
- Successful self-updates restore prior service states and relaunch the tray (`--updated`; `--update-failed` after an incomplete upgrade); the installers are not Authenticode-signed, so they still produce an Unknown publisher UAC warning.
- **Automatic Updates** reads `Updates\status.json` and, over the `FeeSyncer.Updater.Control` pipe, sends check, update-now, and snooze requests (snooze is capped at 24 hours). Controlling the Updater needs an elevated tray; reading status does not.
- The tray notifies once when the SMS service transitions to Stopped, not on every status poll.
- Log **Clear** clears the display; refresh reloads files.
- Log **Export** copies visible text to the clipboard.
- Manual notification Amount is shown in the UI but not currently inserted.
- Tray-based service installation prefers Servy, falls back to `sc.exe`, and uses delayed-auto startup.
- Inno-based installation uses the same Servy-first fallback strategy with delayed-auto startup, registers the services against the `current` junction, and leaves them stopped after a fresh install.
- Tray autostart is installed through the all-users Startup folder.
- Agent console launches preserve failed startup output and wait for a key press before closing.

## Build

```powershell
dotnet build src/Tray/FeeSyncer.Tray.csproj -c Release
dotnet test tests/Tray/FeeSyncer.Tray.Tests.csproj -c Release
dotnet publish src/Tray/FeeSyncer.Tray.csproj -c Release -r win-x64 --self-contained -o build/tray
```

## Follow-Up Work

- Add UI tests for Control Panel, enrollment, settings, About, and logs
- Add service-command completion/error feedback
- Distinguish an intentional stop from an unexpected one (the notification always says "stopped unexpectedly")
- Encrypt or otherwise protect stored credentials
- Insert and validate Amount in manual notifications
- Persist all Agent endpoint edits into Agent machine configuration
- Add semantic-version comparison and release links to update notifications
