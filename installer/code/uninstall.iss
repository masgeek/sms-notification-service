procedure DoUninstall;
var
  PreserveCfg: Integer;
  ExitCode: Integer;
begin
  Log('=== Uninstall started ===');

  { Remove the junction first so nothing can follow it into a version folder. The folders are removed by [UninstallDelete]. }
  if DirExists(ExpandConstant('{app}\current')) then
    RunCmd(ExpandConstant('{cmd}'), '/C rmdir "' + ExpandConstant('{app}\current') + '"');

  Log('Closing tray app...');
  Exec('taskkill.exe', '/f /im {#TrayAppName}.exe', '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if ExitCode = 0 then
    Log('Tray app closed.')
  else
    Log('Tray app was not running.');

  Log('Closing console app...');
  Exec('taskkill.exe', '/f /im {#ConsoleAppName}.exe', '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if ExitCode = 0 then
    Log('Console app closed.')
  else
    Log('Console app was not running.');

  Log('Stopping service...');
  StopService('{#ServiceName}');
  StopService('{#AgentServiceName}');
  WaitForServiceState('{#ServiceName}', 'STOPPED', 30000);
  WaitForServiceState('{#AgentServiceName}', 'STOPPED', 30000);

  Log('Deleting service...');
  if ServiceExists('{#ServiceName}') then
  begin
    DeleteService('{#ServiceName}');
    Sleep(1000);
  end;

  if ServiceExists('{#ServiceName}') then
  begin
    Log('Service still exists. Retrying...');
    DeleteService('{#ServiceName}');
    Sleep(2000);
  end;

  if ServiceExists('{#ServiceName}') then
    Log('Service could not be deleted via sc. Registry cleanup will handle it.')
  else
    Log('Service deleted successfully.');

  if ServiceExists('{#AgentServiceName}') then
  begin
    DeleteService('{#AgentServiceName}');
    Sleep(1000);
  end;

  RemoveEventLog;

  Log('Removing tray app auto-start registry entry (if present)...');
  if RegValueExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#TrayAppName}') then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#TrayAppName}');
    Log('Tray app registry entry removed.');
  end
  else
    Log('Tray app registry entry not found — skipping.');

  { Silent uninstalls must never delete configuration, tokens or logs. }
  if UninstallSilent then
    PreserveCfg := IDYES
  else
    PreserveCfg := MsgBox(
      'Do you want to preserve the configuration and log files?' + #13#10 + #13#10 +
      'Location: ' + ExpandConstant('{commonappdata}\{#ConfigDir}') + #13#10 + #13#10 +
      'Click Yes to keep files for future reinstall.' + #13#10 +
      'Click No to remove all files.',
      mbConfirmation,
      MB_YESNO or MB_DEFBUTTON2
    );

  if PreserveCfg = IDNO then
  begin
    Log('Removing log directory...');
    DelTree(ExpandConstant('{commonappdata}\{#ConfigDir}'), True, True, True);
  end
  else
    Log('Preserving log directory.');

  RegDeleteKeyIncludingSubkeys(HKLM, 'SYSTEM\CurrentControlSet\Services\{#ServiceName}');
  Log('Registry cleanup completed.');

  Log('=== Uninstall completed ===');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    DoUninstall;
end;
