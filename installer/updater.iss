; ============================================================================
; FeeSyncer Updater - separate installer for the update service
; ============================================================================
; The Updater is its own product: own AppId, install directory and version. The only contract with the
; FeeSyncer installer is the registry key HKLM\SOFTWARE\Munywele\FeeSyncer (see docs/silent-auto-updater-plan.md, 3B).
;
; Build:    .\publish.ps1   (produces build\updater)
; Compile:  ISCC.exe /DMyAppVersion=1.2.3 installer\updater.iss
; Output:   installer\output\FeeSyncer-Updater-Setup-<version>.exe
; Silent:   FeeSyncer-Updater-Setup-1.2.3.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART [/APPLYMODE=Immediate|InWindow|AtRestart]
; ============================================================================

#define MyAppName        "FeeSyncer Updater"
#ifndef MyAppVersion
  #define MyAppVersion     "1.0.0"
#endif
#define MyAppPublisher   "Munywele Consulting LTD"
#define MyAppCopyright   "Copyright (C) 2026 Munywele Consulting LTD"
#define UpdaterService   "FeeSyncer.Updater"
#define UpdaterDisplay   "FeeSyncer Updater"
#define UpdaterDesc      "Downloads, verifies and applies signed FeeSyncer updates without user interaction"
#define UpdaterExe       "FeeSyncer.Updater.exe"
#define ConfigDir        "Munywele\FeeSyncer"

[Setup]
AppId={{7D2C9E14-5B3A-4F68-9C71-2E8A6B0D4F35}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://munywele.co.ke
AppCopyright={#MyAppCopyright}
AppVerName={#MyAppName} {#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright={#MyAppCopyright}
DefaultDirName={autopf}\{#MyAppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=FeeSyncer-Updater-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64os
PrivilegesRequired=admin
SetupIconFile=..\src\Updater\favicon.ico
UninstallDisplayIcon={app}\{#UpdaterExe}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
WizardStyle=modern
SetupLogging=yes
UninstallLogging=yes
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Dirs]
Name: "{app}"; Permissions: admins-full system-full everyone-readexec
Name: "{commonappdata}\{#ConfigDir}\logs"; Permissions: admins-full system-full everyone-readexec
; Staged payloads and state. The Updater cuts inheritance and restricts this folder to SYSTEM and
; administrators itself on every start (StateDirectory.Secure); [Dirs] cannot disable inheritance.
Name: "{commonappdata}\{#ConfigDir}\Updates"; Permissions: admins-full system-full

[Files]
Source: "..\build\updater\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json"

[Code]
#include "code\utils.iss"
#include "code\services.iss"

procedure WriteApplyModeIfRequested;
var
  Mode, SettingsFile: String;
begin
  Mode := ExpandConstant('{param:APPLYMODE|}');
  if Mode = '' then
    Exit;

  if (CompareText(Mode, 'Immediate') <> 0) and (CompareText(Mode, 'InWindow') <> 0) and (CompareText(Mode, 'AtRestart') <> 0) then
  begin
    Log('Ignoring unknown /APPLYMODE value: ' + Mode);
    Exit;
  end;

  SettingsFile := ExpandConstant('{commonappdata}\{#ConfigDir}\updatersettings.json');
  if FileExists(SettingsFile) then
  begin
    Log('updatersettings.json already exists; /APPLYMODE ignored.');
    Exit;
  end;

  SaveStringToFile(SettingsFile, '{ "applyMode": "' + Mode + '" }' + #13#10, False);
  Log('Wrote updatersettings.json with applyMode ' + Mode + '.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    // Release the exe before files are replaced during an upgrade.
    if ServiceExists('{#UpdaterService}') and not ServiceIsInState('{#UpdaterService}', 'STOPPED') then
    begin
      Log('Stopping {#UpdaterService} for upgrade.');
      StopService('{#UpdaterService}');
      WaitForServiceState('{#UpdaterService}', 'STOPPED', 30000);
    end;
  end;

  if CurStep = ssPostInstall then
  begin
    WriteApplyModeIfRequested;
    EnsureService('{#UpdaterService}', '{#UpdaterDisplay}', '{#UpdaterDesc}', ExpandConstant('{app}\{#UpdaterExe}'));
    StartService('{#UpdaterService}');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    if ServiceExists('{#UpdaterService}') then
    begin
      StopService('{#UpdaterService}');
      WaitForServiceState('{#UpdaterService}', 'STOPPED', 30000);
      DeleteService('{#UpdaterService}');
    end;
  end;
end;
