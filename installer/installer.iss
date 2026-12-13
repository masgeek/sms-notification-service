; ============================================================================
; FeeSyncer - Production Inno Setup Installer
; ============================================================================
; Requires: Inno Setup 6.4+
; Build:    .\publish.ps1
;           dotnet publish src\Tray\FeeSyncer.Tray.csproj -c Release -r win-x64 --self-contained -o build\tray
; Compile:  Open in Inno Setup Compiler -> Build -> Compile
; Output:   installer\output\FeeSyncer-Setup-<version>.exe
; ============================================================================
;
; Modular structure:
;   code/globals.iss    - Global variables and initialization
;   code/utils.iss      - Utility functions (RunCmd, BoolToStr, JsonEscape)
;   code/services.iss   - Windows Service management
;   code/eventlog.iss   - Windows Event Log helpers
;   code/wizard.iss     - Wizard page initialization and validation
;   code/install.iss    - Install, upgrade, and post-install logic
;   code/uninstall.iss  - Uninstall logic
; ============================================================================

#define MyAppName        "FeeSyncer"
#ifndef MyAppVersion
  #define MyAppVersion     "1.0.0"
#endif
#define MyAppPublisher   "Munywele Consulting LTD"
#define MyAppCopyright   "Copyright (C) 2026 Munywele Consulting LTD"
#define ServiceName      "FeeSyncer.Sms"
#define ServiceDisplay   "FeeSyncer SMS"
#define ServiceDesc      "Listens to SQL Server for SMS notifications and sends them via HTTP API"
#define AgentServiceName "FeeSyncer.Agent"
#define AgentServiceDisplay "FeeSyncer Agent"
#define AgentServiceDesc "Synchronizes school data and processes agent work from the central gateway"
#define TrayAppName      "FeeSyncer.Tray"
#define TrayAppDisplay   "FeeSyncer Tray"
#define ConsoleAppName   "FeeSyncer.Console"
#define ConsoleAppDisplay "FeeSyncer Console"
#define EventLogSource   "FeeSyncer.Sms"
#define ConfigDir        "Munywele\FeeSyncer"
#define ConfigFile       "appsettings.json"
#define LogRetentionDays "7"
#define MaxLogFileSizeMb "10"
#define TrayDir          "Tray"
#define TrayLauncherExe "FeeSyncer.TrayLauncher.exe"
#define ConsoleDir       "Console"
#define AgentDir         "Agent"

; ============================================================================
; [Setup] - Installer metadata, UI, compression, logging
; ============================================================================
[Setup]
AppId={{B8E3F2A1-7C4D-4E6F-8A2B-1D3C5E7F9A0B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://munywele.co.ke
AppSupportURL=https://github.com/masgeek/sms-notification-service/issues
AppUpdatesURL=https://github.com/masgeek/sms-notification-service/releases
AppCopyright={#MyAppCopyright}
AppVerName={#MyAppName} {#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright={#MyAppCopyright}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=output
OutputBaseFilename=FeeSyncer-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64os
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
SetupIconFile=..\src\Tray\favicon.ico
UninstallDisplayIcon={app}\current\FeeSyncer.Sms.exe
UninstallDisplayName={#MyAppName} {#MyAppVersion}
WizardStyle=modern
WizardSizePercent=110
DisableProgramGroupPage=yes
SetupLogging=yes
UninstallLogging=yes
CloseApplications=force
RestartApplications=no

; ============================================================================
; [Languages] - Localisation
; ============================================================================
[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

; ============================================================================
; [Dirs] - Directories created during install
; ============================================================================
[Dirs]
Name: "{app}"; Permissions: everyone-readexec
Name: "{commonappdata}\{#ConfigDir}\logs"; Permissions: admins-full system-full everyone-readexec; Check: ShouldCreateDataDirectories

; ============================================================================
; [Files] - Application binaries (always overwrite)
;           Tray app binaries are always copied; shortcut/registry are optional
; ============================================================================
[Files]
Source: "..\build\service\*"; DestDir: "{app}\versions\{#MyAppVersion}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
Source: "..\build\agent\*"; DestDir: "{app}\versions\{#MyAppVersion}\{#AgentDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
Source: "..\build\tray\*"; DestDir: "{app}\versions\{#MyAppVersion}\{#TrayDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
Source: "..\build\console\*"; DestDir: "{app}\versions\{#MyAppVersion}\{#ConsoleDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
; The launcher is not versioned: it starts the newest Tray build that works and falls back to an older one, so a broken
; Tray release cannot leave anyone without a tray. It is self-contained in both flavors.
Source: "..\build\launcher\*"; DestDir: "{app}\launcher"; Flags: ignoreversion; Excludes: "*.pdb"

; ============================================================================
; [Icons] - Start Menu shortcut
; ============================================================================
[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\launcher\{#TrayLauncherExe}"; WorkingDir: "{app}\launcher"; Comment: "Open SMS Notification Service tray app"; Check: ShouldInstallTrayApp

; Startup folder (all-users — matches admin install mode)
Name: "{commonstartup}\{#TrayAppDisplay}"; \
    Filename: "{app}\launcher\{#TrayLauncherExe}"; \
    WorkingDir: "{app}\launcher"; \
    Comment: "Start SMS Notification Service Tray"; \
    Check: ShouldInstallTrayApp
    
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"

; ============================================================================
; [Registry] - Auto-start tray app on user login
; ============================================================================
;[Registry]
;Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#TrayAppName}"; ValueData: """{app}\{#TrayDir}\{#TrayAppName}.exe"""; Flags: uninsdeletevalue; Check: ShouldInstallTrayApp

[Registry]
; Contract with the separately installed FeeSyncer Updater (docs/silent-auto-updater-plan.md, 3B).
; LayoutVersion 1 = versioned layout ({app}\versions\<ver> + {app}\current junction); the Updater only acts on it.
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: string; ValueName: "InstalledVersion"; ValueData: "{#MyAppVersion}"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: string; ValueName: "Flavor"; ValueData: "SelfContained"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: dword; ValueName: "LayoutVersion"; ValueData: 1; Flags: uninsdeletevalue

[InstallDelete]
; A full install makes the bundled Tray authoritative again; the Updater stages a newer Tray release afterwards if one exists.
Type: filesandordirs; Name: "{app}\tray-releases"

[UninstallDelete]
; Versions staged later by the Updater are not in the uninstall log.
Type: filesandordirs; Name: "{app}\versions"
Type: filesandordirs; Name: "{app}\tray-releases"

; ============================================================================
; [Code] - Pascal Script (modular includes)
; ============================================================================
[Code]
#include "code\utils.iss"
#include "code\services.iss"
#include "code\eventlog.iss"
#include "code\globals.iss"
#include "code\wizard.iss"
#include "code\install.iss"
#include "code\uninstall.iss"
