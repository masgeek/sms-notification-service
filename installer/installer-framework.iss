; ============================================================================
; FeeSyncer - Framework-Dependent Installer
; ============================================================================
; Requires: Inno Setup 6.4+ and .NET 10 Runtime on target machine
; Build:    ./publish-framework.ps1
; Compile:  Open in Inno Setup Compiler -> Build -> Compile
; Output:   installer\output\FeeSyncer-Framework-Setup-<version>.exe
; ============================================================================
;
; Modular structure (shared with installer.iss):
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
#define FrameworkInstall true

; ============================================================================
; [Setup] - Installer metadata, UI, compression, logging
; ============================================================================
[Setup]
AppId={{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}
AppName={#MyAppName} (Framework-dependent)
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://munywele.co.ke
AppSupportURL=https://github.com/masgeek/sms-notification-service/issues
AppUpdatesURL=https://github.com/masgeek/sms-notification-service/releases
AppCopyright={#MyAppCopyright}
AppVerName={#MyAppName} {#MyAppVersion} (Framework)
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright={#MyAppCopyright}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=output
OutputBaseFilename=FeeSyncer-Framework-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64os
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
SetupIconFile=..\src\Tray\favicon.ico
UninstallDisplayIcon={app}\current\FeeSyncer.Sms.exe
UninstallDisplayName={#MyAppName} {#MyAppVersion} (Framework)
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
; [Files] - Framework-dependent binaries
; ============================================================================
[Files]
Source: "..\build\service-framework\*"; DestDir: "{app}\versions\{#MyAppVersion}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
Source: "..\build\agent-framework\*"; DestDir: "{app}\versions\{#MyAppVersion}\{#AgentDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
Source: "..\build\tray-framework\*"; DestDir: "{app}\versions\{#MyAppVersion}\{#TrayDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
Source: "..\build\console-framework\*"; DestDir: "{app}\versions\{#MyAppVersion}\{#ConsoleDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"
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

[Registry]
; Contract with the separately installed FeeSyncer Updater (docs/silent-auto-updater-plan.md, 3B).
; LayoutVersion 1 = versioned layout ({app}\versions\<ver> + {app}\current junction); the Updater only acts on it.
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: string; ValueName: "InstalledVersion"; ValueData: "{#MyAppVersion}"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SOFTWARE\Munywele\FeeSyncer"; ValueType: string; ValueName: "Flavor"; ValueData: "Framework"; Flags: uninsdeletevalue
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
