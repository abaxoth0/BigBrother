function GetPathAttributes(Path: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

procedure RequirePlainPath(Path: String);
var
  Attr: LongWord;
  Parent: String;
begin
  while Length(Path) > 3 do
  begin
    Attr := GetPathAttributes(Path);
    if (Attr <> $FFFFFFFF) and ((Attr and $400) <> 0) then
      RaiseException('Cannot use a reparse point during service recovery: ' + Path);
    Parent := ExtractFileDir(Path);
    if Parent = Path then Break;
    Path := Parent;
  end;
end;

procedure SaveField(const Section, Key, Value: String);
begin
  if not SetIniString(Section, Key, Value, StateFile) then
    RaiseException('Cannot save service recovery information.');
end;

function ServiceHandle(const Name: String; Access: LongWord): LongWord;
var
  Manager: LongWord;
  Error: Integer;
begin
  Manager := OpenSCManager(0, 0, 1);
  if Manager = 0 then RaiseException('Cannot open Windows service manager.');
  try
    Result := OpenService(Manager, Name, Access);
    if Result = 0 then
    begin
      Error := DLLGetLastError;
      if Error <> 1060 then RaiseException('Cannot open ' + Name + ': ' + SysErrorMessage(Error));
    end;
  finally
    CloseServiceHandle(Manager);
  end;
end;

procedure StartAndWait(const Name: String);
var
  Service: LongWord;
  Status: TServiceStatus;
  Count: Integer;
begin
  Service := ServiceHandle(Name, $14);
  if Service = 0 then RaiseException('Service disappeared: ' + Name);
  try
    if not QueryServiceStatus(Service, Status) then RaiseException('Cannot query ' + Name);
    if Status.CurrentState = 4 then Exit;
    if Status.CurrentState <> 2 then
      if not StartService(Service, 0, 0) then RaiseException('Cannot start ' + Name + ': ' + SysErrorMessage(DLLGetLastError));
    for Count := 0 to 299 do
    begin
      if not QueryServiceStatus(Service, Status) then Break;
      if Status.CurrentState = 4 then Exit;
      if Status.CurrentState = 1 then Break;
      Sleep(100);
    end;
    RaiseException(Name + ' did not reach running state.');
  finally
    CloseServiceHandle(Service);
  end;
end;

procedure ConfigureService(const Name, Image: String; Mode: LongWord);
var
  Service: LongWord;
begin
  Service := ServiceHandle(Name, 2);
  if Service = 0 then RaiseException('Previous service disappeared: ' + Name);
  try
    if not ChangeServiceConfig(Service, $FFFFFFFF, Mode, $FFFFFFFF, Image,
        0, 0, 0, 0, 0, 0) then RaiseException('Cannot configure ' + Name + ': ' + SysErrorMessage(DLLGetLastError));
  finally
    CloseServiceHandle(Service);
  end;
end;

procedure SnapshotService(const Name: String);
var
  Key, Image: String;
  Mode, Service: LongWord;
  Status: TServiceStatus;
begin
  Service := ServiceHandle(Name, 4);
  if Service = 0 then
  begin
    SaveField(Name, 'exists', '0');
    Exit;
  end;
  try
    Key := 'SYSTEM\CurrentControlSet\Services\' + Name;
    if not RegQueryStringValue(HKLM, Key, 'ImagePath', Image) or
       not RegQueryDWordValue(HKLM, Key, 'Start', Mode) or
       not QueryServiceStatus(Service, Status) then RaiseException('Cannot snapshot ' + Name);
    SaveField(Name, 'exists', '1');
    SaveField(Name, 'image', '=' + Image);
    SaveField(Name, 'mode', IntToStr(Mode));
    if Status.CurrentState = 1 then SaveField(Name, 'running', '0')
    else SaveField(Name, 'running', '1');
  finally
    CloseServiceHandle(Service);
  end;
end;

procedure RestoreService(const Name: String);
var
  Image: String;
begin
  if GetIniString(Name, 'exists', '', StateFile) = '0' then
    StopService(Name, True)
  else
  begin
    Image := GetIniString(Name, 'image', '', StateFile);
    if Copy(Image, 1, 1) <> '=' then RaiseException('Missing saved service configuration for ' + Name);
    ConfigureService(Name, Copy(Image, 2, Length(Image)), GetIniInt(Name, 'mode', -1, 0, 4, StateFile));
  end;
end;

procedure SnapshotFile(const Relative: String);
var
  Source, Backup, Hash: String;
begin
  Source := AddBackslash(ExpandConstant('{app}')) + Relative;
  RequirePlainPath(Source);
  if DirExists(Source) then RaiseException('A directory occupies the payload destination: ' + Source);
  Hash := '-';
  if FileExists(Source) then
  begin
    Backup := BackupDir + '\files\' + Relative;
    if not ForceDirectories(ExtractFileDir(Backup)) or not FileCopy(Source, Backup, False) then
      RaiseException('Cannot back up ' + Source);
    Hash := GetSHA256OfFile(Backup);
    if CompareText(Hash, GetSHA256OfFile(Source)) <> 0 then RaiseException('File changed during backup: ' + Source);
  end;
  SaveField('files', Relative, Hash);
  SaveField('names', IntToStr(FileCount), Relative);
  FileCount := FileCount + 1;
end;

procedure FinishRecovery;
begin
  if not DeleteFile(BackupDir + '\pending') then RaiseException('Cannot complete the service recovery journal.');
  RecoveryPending := False;
  if not DelTree(BackupDir, True, True, True) then Log('Could not remove old setup backups.');
end;

procedure BeginRecovery;
begin
  RequirePlainPath(BackupDir);
  if DirExists(BackupDir) then
  begin
    if not FileExists(StateFile) then RaiseException('Recovery directory is already occupied: ' + BackupDir);
    if not DelTree(BackupDir, True, True, True) then RaiseException('Cannot remove an incomplete backup.');
  end;
  if not ForceDirectories(BackupDir) then RaiseException('Cannot create a service recovery directory.');
  FileCount := 0;
  SaveField('installation', 'path', ExpandConstant('{app}'));
  SnapshotService('{#ServiceName}');
#if Product == "Client"
  SnapshotService('BigBrother Web Proxy');
  SnapshotService('BigBrother Firewall');
  SnapshotService('BigBrother.Client');
#endif
#define PayloadFile(str Dir, str Name) "  SnapshotFile('" + (Dir == "" ? "" : Dir + "\") + Name + "');"
#if Product == "Client"
#include "client-payload-files.iss"
  SnapshotFile('client-payload-v2.txt');
#else
#include "server-payload-files.iss"
#endif
#undef PayloadFile
  SaveField('installation', 'count', IntToStr(FileCount));
  if not SaveStringToFile(BackupDir + '\pending', '1', False) then RaiseException('Cannot activate the setup recovery journal.');
  RecoveryPending := True;
end;

procedure RestoreFile(const Relative: String);
var
  Source, Destination, Hash: String;
begin
  Hash := GetIniString('files', Relative, '', StateFile);
  if Hash = '' then RaiseException('Missing backup hash: ' + Relative);
  Destination := AddBackslash(ExpandConstant('{app}')) + Relative;
  RequirePlainPath(Destination);
  if Hash = '-' then
  begin
    if FileExists(Destination) and not DeleteFile(Destination) then RaiseException('Cannot remove ' + Destination);
    Exit;
  end;
  Source := BackupDir + '\files\' + Relative;
  RequirePlainPath(Source);
  if CompareText(GetSHA256OfFile(Source), Hash) <> 0 then RaiseException('Damaged setup backup: ' + Source);
  if FileExists(Destination) then
    if CompareText(GetSHA256OfFile(Destination), Hash) = 0 then Exit;
  if not ForceDirectories(ExtractFileDir(Destination)) or not FileCopy(Source, Destination, False) then
    RaiseException('Cannot restore ' + Destination);
  if CompareText(GetSHA256OfFile(Destination), Hash) <> 0 then RaiseException('Restored file hash mismatch: ' + Destination);
end;

procedure RestoreInstallation;
var
  Relative: String;
  Index, Count: Integer;
begin
  RequirePlainPath(BackupDir);
  if CompareText(GetIniString('installation', 'path', '', StateFile), ExpandConstant('{app}')) <> 0 then
    RaiseException('A pending installation must first be recovered in its original directory.');
  RecoveryPending := True;
  StopService('{#ServiceName}', False);
#if Product == "Client"
  if GetIniString('BigBrother Web Proxy', 'exists', '', StateFile) <> '' then
    StopService('BigBrother Web Proxy', False);
  if GetIniString('policy', 'changingWeb', '', StateFile) = '1' then
  begin
    if GetIniString('BigBrother Web Proxy', 'exists', '0', StateFile) = '1' then
      RunRequired(ExpandConstant('{app}\BigBrother Web Proxy.exe'), '--enable', 'Cannot restore managed HTTPS settings.')
    else RunRequired(ExpandConstant('{app}\BigBrother Web Proxy.exe'), '--disable', 'Cannot remove managed HTTPS settings.');
    SaveField('policy', 'changingWeb', '0');
  end;
  Relative := GetIniString('policy', 'inspection', '', StateFile);
  if Relative <> '' then
  begin
    RequirePlainPath(ExpandConstant('{app}\config\config.ini'));
    if Relative = 'missing' then DeleteIniEntry('filtration', 'inspect_web_names', ExpandConstant('{app}\config\config.ini'))
    else if not SetIniString('filtration', 'inspect_web_names', Relative, ExpandConstant('{app}\config\config.ini')) then
      RaiseException('Cannot restore website filtering mode.');
  end;
  Relative := GetIniString('policy', 'offline', '', StateFile);
  if Relative <> '' then
  begin
    if Relative = 'missing' then DeleteIniEntry('filtration', 'auto_disable', ExpandConstant('{app}\config\config.ini'))
    else if not SetIniString('filtration', 'auto_disable', Relative, ExpandConstant('{app}\config\config.ini')) then
      RaiseException('Cannot restore offline policy.');
  end;
  StopService('BigBrother.Client', False);
  StopService('BigBrother Firewall', False);
#endif
  Count := StrToInt(GetIniString('installation', 'count', '', StateFile));
  if Count < 1 then RaiseException('Cannot read the setup file inventory.');
  for Index := 0 to Count - 1 do
  begin
    Relative := GetIniString('names', IntToStr(Index), '', StateFile);
    if (Relative = '') or (Pos('/', Relative) <> 0) or (Pos('..', Relative) <> 0) or (Pos(':', Relative) <> 0) or
       (Copy(Relative, 1, 1) = '\') then RaiseException('Invalid backup path.');
    RestoreFile(Relative);
  end;
  RestoreService('{#ServiceName}');
#if Product == "Client"
  if GetIniString('BigBrother Web Proxy', 'exists', '', StateFile) <> '' then
    RestoreService('BigBrother Web Proxy');
  RestoreService('BigBrother Firewall');
  if GetIniString('BigBrother Web Proxy', 'running', '', StateFile) = '1' then StartAndWait('BigBrother Web Proxy');
  if GetIniString('BigBrother.Client', 'running', '', StateFile) = '1' then StartAndWait('BigBrother.Client');
#endif
  if GetIniString('{#ServiceName}', 'running', '', StateFile) = '1' then StartAndWait('{#ServiceName}');
#if Product == "Client"
  if GetIniString('BigBrother Firewall', 'running', '', StateFile) = '1' then StartAndWait('BigBrother Firewall')
  else StopService('BigBrother Firewall', False);
#endif
  FinishRecovery;
end;
