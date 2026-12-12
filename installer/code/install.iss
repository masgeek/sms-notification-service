// ---- Versioned layout: files live in {app}\versions\<ver>, {app}\current is a junction to the active version ----
function CurrentLinkPath: String;
begin
  Result := ExpandConstant('{app}\current');
end;

procedure RemoveCurrentLink;
begin
  { rmdir removes a junction without touching its target and refuses a real, non-empty directory. }
  if DirExists(CurrentLinkPath) then
    RunCmd(ExpandConstant('{cmd}'), '/C rmdir "' + CurrentLinkPath + '"');
end;

procedure PointCurrentAtThisVersion;
var
  Target: String;
begin
  Target := ExpandConstant('{app}\versions\{#MyAppVersion}');
  if not DirExists(Target) then
    RaiseException('The version folder was not created: ' + Target);

  RemoveCurrentLink;
  if DirExists(CurrentLinkPath) then
    RaiseException('Could not replace the current version link: ' + CurrentLinkPath);

  if RunCmd(ExpandConstant('{cmd}'), '/C mklink /J "' + CurrentLinkPath + '" "' + Target + '"') <> 0 then
    RaiseException('Could not create the current version link: ' + CurrentLinkPath);

  if not DirExists(CurrentLinkPath) then
    RaiseException('The current version link was not created: ' + CurrentLinkPath);

  Log('Active version link: ' + CurrentLinkPath + ' -> ' + Target);
end;

function IsFlatLayoutInstall: Boolean;
begin
  // An install from before the versioned layout has the service exe directly in {app} and no current link.
  Result := FileExists(ExpandConstant('{app}\FeeSyncer.Sms.exe')) and not DirExists(CurrentLinkPath);
end;

procedure RemoveFlatLayoutFiles;
var
  AppDir, EntryName: String;
  FindRec: TFindRec;
begin
  { Runs only after the new layout is live. The uninstaller (unins*), versions and current are never touched. }
  AppDir := ExpandConstant('{app}');
  if FindFirst(AppDir + '\*', FindRec) then
  begin
    try
      repeat
        EntryName := FindRec.Name;
        if (EntryName <> '.') and (EntryName <> '..') and
           (CompareText(EntryName, 'versions') <> 0) and (CompareText(EntryName, 'current') <> 0) and
           (CompareText(Copy(EntryName, 1, 5), 'unins') <> 0) then
        begin
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if (CompareText(EntryName, '{#AgentDir}') = 0) or (CompareText(EntryName, '{#TrayDir}') = 0) or
               (CompareText(EntryName, '{#ConsoleDir}') = 0) then
            begin
              if not DelTree(AppDir + '\' + EntryName, True, True, True) then
                Log('Could not fully remove the old folder ' + EntryName + '; it is harmless and can be deleted later.');
            end;
          end
          else if not DeleteFile(AppDir + '\' + EntryName) then
            Log('Could not remove the old file ' + EntryName + '.');
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
  Log('Removed the files of the flat (pre-update) layout.');
end;

function ServiceBinary(const RelativePath: String): String;
begin
  Result := CurrentLinkPath + '\' + RelativePath;
end;

function StartTrayAsOriginalUser(const Arguments: String): Boolean;
var
  ResultCode: Integer;
  TrayPath: String;
begin
  TrayPath := ExpandConstant('{app}\current\{#TrayDir}\{#TrayAppName}.exe');
  Result := ExecAsOriginalUser(TrayPath, Arguments, ExtractFileDir(TrayPath), SW_SHOWNORMAL,
    ewNoWait, ResultCode);
  if not Result then
    Log('ExecAsOriginalUser failed; tray will not be started with the elevated installer token.');
end;

procedure MaybeStartTrayApp;
var
  ResultCode: Integer;
  TrayPath: String;
  CommandLine: String;
begin
  if SelfUpdateMode then
  begin
    if RestartTrayAfterSelfUpdate then
    begin
      Log('Restarting tray app as the original user after self-update...');
      if not StartTrayAsOriginalUser('--updated') then
        Log('Failed to restart the tray app after self-update.');
    end;
    Exit;
  end;

  if InstallTrayApp and StartTrayAfter then
  begin
    TrayPath := ExpandConstant('{app}\current\{#TrayDir}\{#TrayAppName}.exe');
    CommandLine := '/c timeout /t 2 /nobreak >nul & start "" "' + TrayPath + '" --setup';
    Log('Scheduling tray app to start after installer exit...');
    ShellExec('', ExpandConstant('{cmd}'), CommandLine, ExpandConstant('{app}'), SW_HIDE, ewNoWait, ResultCode);
    Log('Tray app startup scheduled.');
  end;
end;

procedure DoFreshInstall;
begin
  Log('=== Fresh install started ===');

  RegisterEventLog;
  Log('Configuration is managed by the application; installer will not write credentials.');

  PointCurrentAtThisVersion;

  Log('Creating or updating Windows services...');
  EnsureService('{#ServiceName}', '{#ServiceDisplay}', '{#ServiceDesc}', ServiceBinary('FeeSyncer.Sms.exe'));
  EnsureService('{#AgentServiceName}', '{#AgentServiceDisplay}', '{#AgentServiceDesc}', ServiceBinary('{#AgentDir}\FeeSyncer.Agent.exe'));

  Log('Services installed but left stopped until configuration and connection checks pass.');

  if SelfUpdateMode then
    SelfUpdateSucceeded := True;
  Log('=== Fresh install completed; only the tray monitor will be started ===');
  MaybeStartTrayApp;
end;

procedure DoUpgrade;
begin
  Log('=== Upgrade started ===');

  SmsServiceWasRunning := ServiceIsRunning('{#ServiceName}');
  AgentServiceWasRunning := ServiceIsRunning('{#AgentServiceName}');
  UpgradeShutdownStarted := True;
  StopServiceForUpgrade('{#ServiceName}');
  StopServiceForUpgrade('{#AgentServiceName}');

  MigratingFromFlat := IsFlatLayoutInstall;
  if MigratingFromFlat then
    Log('Flat (pre-update) layout detected; it is migrated to the versioned layout after the new files are installed.')
  else
  begin
    EnsureService('{#ServiceName}', '{#ServiceDisplay}', '{#ServiceDesc}', ServiceBinary('FeeSyncer.Sms.exe'));
    EnsureService('{#AgentServiceName}', '{#AgentServiceDisplay}', '{#AgentServiceDesc}', ServiceBinary('{#AgentDir}\FeeSyncer.Agent.exe'));
  end;

  Log('Configuration is managed by the application; existing configuration was not changed.');

  Log('=== Upgrade pre-install completed (files will be replaced, service restarted in post-install) ===');
end;

procedure DoPostUpgrade;
var
  SmsServiceRestarted: Boolean;
  AgentServiceRestarted: Boolean;
begin
  PointCurrentAtThisVersion;

  if MigratingFromFlat then
  begin
    { The old files stay in place until here so a failed upgrade can still restore the previous services. }
    EnsureService('{#ServiceName}', '{#ServiceDisplay}', '{#ServiceDesc}', ServiceBinary('FeeSyncer.Sms.exe'));
    EnsureService('{#AgentServiceName}', '{#AgentServiceDisplay}', '{#AgentServiceDesc}', ServiceBinary('{#AgentDir}\FeeSyncer.Agent.exe'));
    RemoveFlatLayoutFiles;
  end;

  SmsServiceRestarted := RestartServiceAfterUpgrade('{#ServiceName}', SmsServiceWasRunning);
  AgentServiceRestarted := RestartServiceAfterUpgrade('{#AgentServiceName}', AgentServiceWasRunning);

  if not SmsServiceRestarted then
    RaiseException('The {#ServiceName} service did not start successfully after the upgrade.');
  if not AgentServiceRestarted then
    RaiseException('The {#AgentServiceName} service did not start successfully after the upgrade.');

  SelfUpdateSucceeded := True;
  Log('=== Upgrade completed; prior service running state restored ===');
  MaybeStartTrayApp;
end;

procedure DeinitializeSetup;
begin
  if UpgradeShutdownStarted and not SelfUpdateSucceeded then
  begin
    Log('Upgrade did not complete; restoring prior service running state.');
    RestartServiceAfterUpgrade('{#ServiceName}', SmsServiceWasRunning);
    RestartServiceAfterUpgrade('{#AgentServiceName}', AgentServiceWasRunning);
  end;

  if SelfUpdateMode and RestartTrayAfterSelfUpdate and not SelfUpdateSucceeded then
  begin
    Log('Self-update did not complete; restarting tray with failure status.');
    if not StartTrayAsOriginalUser('--update-failed') then
      Log('Failed to restart the tray app after an unsuccessful self-update.');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  case CurStep of
    ssInstall:
      begin
        #ifdef FrameworkInstall
        if not CheckDotNetRuntime then
        begin
          MsgBox('.NET 10 Runtime is required but was not detected.' + #13#10 +
                 'Please install the .NET 10 Runtime and try again.' + #13#10#13#10 +
                 'https://dotnet.microsoft.com/download/dotnet/10.0',
                 mbError, MB_OK);
          Abort;
        end;
        #endif
        if UpgradeMode then
          DoUpgrade;
      end;

    ssPostInstall:
      begin
        if UpgradeMode then
          DoPostUpgrade
        else
          DoFreshInstall;
      end;
  end;
end;
