[Tasks]
#if Product == "Client"
Name: serviceautomatic; Description: "Automatic (when Windows starts)"; GroupDescription: "Client backend service startup (BigBrother Client):"; Flags: exclusive
Name: servicemanual; Description: "Manual (on demand)"; GroupDescription: "Client backend service startup (BigBrother Client):"; Flags: exclusive unchecked
Name: firewallautomatic; Description: "Start BigBrother Firewall automatically when Windows starts"; GroupDescription: "Firewall service startup:"
Name: startclientservice; Description: "Start the client backend service now"; GroupDescription: "After installation:"
#else
Name: servicemanual; Description: "Manual (on demand)"; GroupDescription: "Service startup:"; Flags: exclusive
Name: serviceautomatic; Description: "Automatic (when Windows starts)"; GroupDescription: "Service startup:"; Flags: exclusive unchecked
#endif
Name: verifygithub; Description: "Verify this installer against GitHub SHA256SUMS (requires Internet access)"; GroupDescription: "Release verification:"; Flags: unchecked

#include "release-checksums.iss"

[Code]
type
  TServiceStatus = record
    ServiceType: LongWord;
    CurrentState: LongWord;
    ControlsAccepted: LongWord;
    Win32ExitCode: LongWord;
    ServiceSpecificExitCode: LongWord;
    CheckPoint: LongWord;
    WaitHint: LongWord;
  end;

var
  PostInstallFailed, RecoveryPending: Boolean;
  BackupDir, StateFile: String;
  FileCount: Integer;

#if Product == "Client"
var
  OfflinePage, WebProxyPage: TInputOptionWizardPage;

procedure InitializeWizard;
var
  Offline, Web: String;
begin
  OfflinePage := CreateInputOptionPage(wpSelectTasks, 'Offline network filtering',
    'Choose how this client behaves without an authenticated server session.',
    'The local fallback whitelist setting determines which rules apply offline.', True, False);
  OfflinePage.Add('Keep existing setting (fresh installation: pause filtering)');
  OfflinePage.Add('Pause network filtering while disconnected');
  OfflinePage.Add('Continue network filtering while disconnected');
  Offline := Lowercase(ExpandConstant('{param:OFFLINEFILTERING|keep}'));
  if Offline = 'keep' then OfflinePage.SelectedValueIndex := 0
  else if Offline = 'pause' then OfflinePage.SelectedValueIndex := 1
  else if Offline = 'enforce' then OfflinePage.SelectedValueIndex := 2
  else RaiseException('OFFLINEFILTERING must be keep, pause or enforce.');
  WebProxyPage := CreateInputOptionPage(OfflinePage.ID, 'Managed HTTPS filtering',
    'Enforce individual website rules on shared IP addresses.',
    'Enabling this option trusts a unique local certificate authority on this PC and configures Edge and Chrome to use the local inspection service. HTTPS clients must support this proxy.', True, False);
  WebProxyPage.Add('Keep existing setting (fresh installation: off)');
  WebProxyPage.Add('Enable managed HTTPS filtering');
  WebProxyPage.Add('Disable managed HTTPS filtering and remove local certificate trust');
  Web := Lowercase(ExpandConstant('{param:WEBPROXY|keep}'));
  if Web = 'keep' then WebProxyPage.SelectedValueIndex := 0
  else if Web = 'enable' then WebProxyPage.SelectedValueIndex := 1
  else if Web = 'disable' then WebProxyPage.SelectedValueIndex := 2
  else RaiseException('WEBPROXY must be keep, enable or disable.');
end;
#endif

function OpenSCManager(MachineName, DatabaseName, Access: LongWord): LongWord;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenService(Manager: LongWord; Name: String; Access: LongWord): LongWord;
  external 'OpenServiceW@advapi32.dll stdcall';
function QueryServiceStatus(Service: LongWord; var Status: TServiceStatus): Boolean;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function ControlService(Service, Control: LongWord; var Status: TServiceStatus): Boolean;
  external 'ControlService@advapi32.dll stdcall';
function DeleteService(Service: LongWord): Boolean;
  external 'DeleteService@advapi32.dll stdcall';
function CloseServiceHandle(Handle: LongWord): Boolean;
  external 'CloseServiceHandle@advapi32.dll stdcall';

function ChangeServiceConfig(Service, ServiceType, StartType, ErrorControl: LongWord;
  BinaryPath: String; LoadOrderGroup, TagId, Dependencies, Account, Password, DisplayName: LongWord): Boolean;
  external 'ChangeServiceConfigW@advapi32.dll stdcall';
function StartService(Service, ArgCount, Args: LongWord): Boolean;
  external 'StartServiceW@advapi32.dll stdcall';

function DefaultInstallDir(Param: String): String;
var
  OldUninstaller: String;
begin
  Result := ExpandConstant('{autopf}\{#InstallFolder}');
  if RegQueryStringValue(HKLM32,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductName}',
    'UninstallString', OldUninstaller) then
    Result := ExtractFileDir(RemoveQuotes(OldUninstaller));
end;

procedure StopService(const ServiceName: String; Remove: Boolean);
var
  Manager, Service: LongWord;
  Status: TServiceStatus;
  Attempt, Error: Integer;
begin
  Manager := OpenSCManager(0, 0, 1);
  if Manager = 0 then
    RaiseException('Cannot open the Windows service manager: ' + SysErrorMessage(DLLGetLastError));
  try
    Service := OpenService(Manager, ServiceName, $10024);
    if Service = 0 then
    begin
      Error := DLLGetLastError;
      if Error = 1060 then Exit;
      RaiseException('Cannot open ' + ServiceName + ': ' + SysErrorMessage(Error));
    end;
    try
      if not QueryServiceStatus(Service, Status) then
        RaiseException('Cannot query ' + ServiceName + '.');
      if Status.CurrentState <> 1 then
      begin
        if Status.CurrentState <> 3 then
          if not ControlService(Service, 1, Status) then
            RaiseException('Cannot stop ' + ServiceName + ': ' + SysErrorMessage(DLLGetLastError));
        for Attempt := 1 to 300 do
        begin
          if not QueryServiceStatus(Service, Status) then
            RaiseException('Cannot query ' + ServiceName + '.');
          if Status.CurrentState = 1 then Break;
          Sleep(100);
        end;
        if Status.CurrentState <> 1 then
          RaiseException(ServiceName + ' did not stop within 30 seconds.');
      end;
      if not Remove then Exit;
      if not DeleteService(Service) then
        RaiseException('Cannot delete ' + ServiceName + ': ' + SysErrorMessage(DLLGetLastError));
    finally
      CloseServiceHandle(Service);
    end;
    for Attempt := 1 to 300 do
    begin
      Service := OpenService(Manager, ServiceName, 4);
      if Service = 0 then
      begin
        Error := DLLGetLastError;
        if Error = 1060 then Exit;
        if Error <> 1072 then
          RaiseException('Cannot verify service removal: ' + SysErrorMessage(Error));
      end
      else
        CloseServiceHandle(Service);
      Sleep(100);
    end;
    RaiseException(ServiceName + ' is still marked for deletion. Close Services and retry.');
  finally
    CloseServiceHandle(Manager);
  end;
end;

procedure RunRequired(const Filename, Parameters, ErrorMessage: String);
var
  ExitCode: Integer;
begin
  Log('Running: ' + Filename + ' ' + Parameters);
  if not Exec(Filename, Parameters, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    RaiseException(ErrorMessage + ' ' + SysErrorMessage(ExitCode));
  if ExitCode <> 0 then
    RaiseException(ErrorMessage + ' Exit code: ' + IntToStr(ExitCode));
end;

procedure RemoveFirewallRule(const Name, Filters: String);
var
  ExitCode: Integer;
begin
  if not Exec(ExpandConstant('{sys}\netsh.exe'),
    'advfirewall firewall delete rule name="' + Name + '" dir=in ' + Filters, '',
    SW_HIDE, ewWaitUntilTerminated, ExitCode) or (ExitCode <> 0) then
    Log('Firewall cleanup found no matching rule or failed: ' + Name + ' (' + IntToStr(ExitCode) + ')');
end;

procedure RemoveLegacyClientRules;
var
  Script, Shell: String;
  ExitCode: Integer;
begin
  Shell := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  Script := '$ErrorActionPreference=''Stop''; Get-NetFirewallRule -PolicyStore PersistentStore | ' +
    'Where-Object { $_.Direction -eq ''Inbound'' -and $_.Action -eq ''Allow'' -and [int]$_.Profile -eq 3 ' +
    '-and $_.DisplayName -in @(''BigBrother Server (TCP 1984)'',''BigBrother Discovery (UDP 42069)'') } | ' +
    'ForEach-Object { $r=$_; $p=$r|Get-NetFirewallPortFilter; $a=$r|Get-NetFirewallApplicationFilter; ' +
    '$scope=$r|Get-NetFirewallAddressFilter; if ($a.Program -eq ''Any'' -and ' +
    '($scope.RemoteAddress -join '','') -eq ''Any'' -and ($scope.LocalAddress -join '','') -eq ''Any'' -and ' +
    '(($r.DisplayName -eq ''BigBrother Server (TCP 1984)'' -and $p.Protocol -eq ''TCP'' -and ' +
    '($p.LocalPort -join '','') -eq ''1984'') -or ($r.DisplayName -eq ''BigBrother Discovery (UDP 42069)'' ' +
    '-and $p.Protocol -eq ''UDP'' -and ($p.LocalPort -join '','') -eq ''42069''))) { $r|Remove-NetFirewallRule } }';
  if not Exec(Shell, '-NoProfile -NonInteractive -Command "' + Script + '"', '', SW_HIDE, ewWaitUntilTerminated, ExitCode) or
    (ExitCode <> 0) then Log('Legacy firewall rule inspection failed: ' + IntToStr(ExitCode));
end;

#include "setup-recovery.iss"

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if WizardIsTaskSelected('verifygithub') then
    try
      CheckSetupChecksum;
    except
      Result := 'GitHub release verification failed: ' + GetExceptionMessage;
      Exit;
    end;
  try
    BackupDir := ExpandConstant('{commonpf64}\BigBrother Setup Recovery\{#Product}');
    if (Pos(Uppercase(AddBackslash(BackupDir)), Uppercase(AddBackslash(ExpandConstant('{app}')))) = 1) or
       (Pos(Uppercase(AddBackslash(ExpandConstant('{app}'))), Uppercase(AddBackslash(BackupDir))) = 1) then
      RaiseException('Choose an install directory separate from the setup recovery directory.');
    StateFile := BackupDir + '\state.ini';
    if FileExists(BackupDir + '\pending') then RestoreInstallation;
    ExtractTemporaryFiles('{app}\*');
    BeginRecovery;
    StopService('{#ServiceName}', False);
#if Product == "Client"
    StopService('BigBrother Web Proxy', False);
    StopService('BigBrother.Client', False);
    StopService('BigBrother Firewall', False);
#endif
  except
    Result := GetExceptionMessage;
    if RecoveryPending then
      try
        RestoreInstallation;
      except
        Result := Result + #13#10 + 'Recovery pending: ' + GetExceptionMessage;
      end;
  end;
end;

function ServiceStartType(const AutomaticTask: String): LongWord;
begin
  if WizardIsTaskSelected(AutomaticTask) then Result := 2 else Result := 3;
end;

procedure InstallService(const Name, Image, Task, Description: String);
var
  StartMode: String;
begin
  if GetIniString(Name, 'exists', '', StateFile) = '1' then
    ConfigureService(Name, '"' + Image + '"', ServiceStartType(Task))
  else
  begin
    if WizardIsTaskSelected(Task) then StartMode := 'auto' else StartMode := 'demand';
    RunRequired(ExpandConstant('{sys}\sc.exe'), 'create "' + Name + '" binPath= "\"' +
      Image + '\"" start= ' + StartMode + ' DisplayName= "' + Name + '"', 'Cannot create ' + Name);
    RunRequired(ExpandConstant('{sys}\sc.exe'), 'description "' + Name + '" "' + Description + '"',
      'Cannot set service description for ' + Name);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  OldUninstaller: String;
begin
  if CurStep = ssPostInstall then
  begin
    PostInstallFailed := True;
    RunRequired(ExpandConstant('{app}\{#DaemonName}'), '--secure-storage',
      'Secret permissions setup failed.');
#if Product == "Client"
    InstallService('{#ServiceName}', ExpandConstant('{app}\{#ServiceExe}'), 'serviceautomatic',
      'Coordinates client applications, server communication and firewall controls.');
    InstallService('BigBrother Firewall', ExpandConstant('{app}\BigBrother Firewall.exe'), 'firewallautomatic',
      'Filters traffic under control of BigBrother Client.');
    if OfflinePage.SelectedValueIndex <> 0 then
    begin
      SaveField('policy', 'offline', GetIniString('filtration', 'auto_disable', 'missing', ExpandConstant('{app}\config\config.ini')));
      if OfflinePage.SelectedValueIndex = 1 then
        RunRequired(ExpandConstant('{app}\{#DaemonName}'), '--offline-filtering pause', 'Cannot set offline policy.')
      else RunRequired(ExpandConstant('{app}\{#DaemonName}'), '--offline-filtering enforce', 'Cannot set offline policy.');
    end;
    if WebProxyPage.SelectedValueIndex = 1 then
    begin
      SaveField('policy', 'changingWeb', '1');
      RunRequired(ExpandConstant('{app}\BigBrother Web Proxy.exe'), '--enable', 'Cannot enable managed HTTPS.');
      InstallService('BigBrother Web Proxy', ExpandConstant('{app}\BigBrother Web Proxy.exe'), 'serviceautomatic',
        'Validates approved website destinations for local browsers.');
      StartAndWait('BigBrother Web Proxy');
    end
    else if WebProxyPage.SelectedValueIndex = 2 then
    begin
      SaveField('policy', 'changingWeb', '1');
      RunRequired(ExpandConstant('{app}\BigBrother Web Proxy.exe'), '--disable', 'Cannot remove managed HTTPS settings.');
      { Keep an existing stopped definition until recovery commits. }
    end
    else if GetIniString('BigBrother Web Proxy', 'running', '', StateFile) = '1' then
      StartAndWait('BigBrother Web Proxy');
    if WizardIsTaskSelected('startclientservice') then StartAndWait('{#ServiceName}');
    if DirExists(ExpandConstant('{app}\Components')) then
      RunRequired(ExpandConstant('{app}\Maintenance\BigBrother Maintenance.exe'), '--install-components', 'Cannot register client components.');
#else
    InstallService('{#ServiceName}', ExpandConstant('{app}\{#ServiceExe}'), 'serviceautomatic',
      'Manages whitelists, clients, and serves discovery.');
    if GetIniString('{#ServiceName}', 'running', '', StateFile) = '1' then StartAndWait('{#ServiceName}');
#endif
    FinishRecovery;
    PostInstallFailed := False;
#if Product == "Client"
    try
      StopService('BigBrother.Client', True);
    except
      Log('Service migration finished. Legacy service cleanup requires a Setup retry: ' + GetExceptionMessage);
      PostInstallFailed := True;
    end;
    RemoveLegacyClientRules;
    if WebProxyPage.SelectedValueIndex = 2 then StopService('BigBrother Web Proxy', True);
    if RegQueryStringValue(HKLM32, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\BigBrother',
       'UninstallString', OldUninstaller) and
       (CompareText(RemoveQuotes(OldUninstaller), ExpandConstant('{app}\uninstall.exe')) = 0) then
      RegDeleteKeyIncludingSubkeys(HKLM32, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\BigBrother');
    if RegQueryStringValue(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\BigBrother',
       'UninstallString', OldUninstaller) and
       (CompareText(RemoveQuotes(OldUninstaller), ExpandConstant('{app}\uninstall.exe')) = 0) then
      RegDeleteKeyIncludingSubkeys(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\BigBrother');
#endif
    DeleteFile(ExpandConstant('{app}\uninstall.exe'));
    RegDeleteKeyIncludingSubkeys(HKLM32, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductName}');
  end;
end;

procedure DeinitializeSetup;
begin
  if RecoveryPending then
    try
      RestoreInstallation;
    except
      Log('Recovery pending. Rerun Setup in the same folder: ' + GetExceptionMessage);
    end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if PostInstallFailed then Result := 1 else Result := 0;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
#if Product == "Client"
    if RegKeyExists(HKLM64, 'Software\BigBrother\Updates\Managed') then
      RunRequired(ExpandConstant('{app}\Maintenance\BigBrother Maintenance.exe'), '--disable-managed-updates', 'Cannot unregister automatic updates.');
    if DirExists(ExpandConstant('{app}\Components')) then
      RunRequired(ExpandConstant('{app}\Maintenance\BigBrother Maintenance.exe'), '--remove-components', 'Cannot remove client components.');
#endif
    StopService('{#ServiceName}', True);
#if Product == "Client"
    StopService('BigBrother Web Proxy', False);
    if RegValueExists(HKLM64, 'Software\BigBrother\WebProxy', 'RootCertificate') then
      RunRequired(ExpandConstant('{app}\BigBrother Web Proxy.exe'), '--disable', 'Cannot remove managed HTTPS settings.');
    StopService('BigBrother Web Proxy', True);
    StopService('BigBrother Firewall', True);
#endif
    if FileExists(ExpandConstant('{app}\BigBrother Notifications.exe')) then
      if not Exec(ExpandConstant('{app}\BigBrother Notifications.exe'),
        '--unregister-all {#Product}', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ExitCode) then
        Log('Could not launch notification registration cleanup.')
      else if ExitCode <> 0 then
        Log('Notification registration cleanup returned ' + IntToStr(ExitCode));
#if Product == "Server"
    RemoveFirewallRule('BigBrother Server (TCP)', 'program="' + ExpandConstant('{app}\{#DaemonName}') + '" protocol=tcp');
    RemoveFirewallRule('BigBrother Discovery (UDP 42069)', 'program="' + ExpandConstant('{app}\{#DaemonName}') + '" protocol=udp');
    RemoveFirewallRule('BigBrother Server Discovery (UDP)', 'program="' + ExpandConstant('{app}\{#DaemonName}') + '" protocol=udp');
#else
    RemoveLegacyClientRules;
#endif
  end;
end;
