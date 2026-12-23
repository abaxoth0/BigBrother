var
  OperatorPage: TInputQueryWizardPage;

function GetUserNameEx(Format: Integer; Buffer: String; var Size: LongWord): Boolean;
  external 'GetUserNameExW@secur32.dll stdcall';

procedure InitializeWizard;
var
  Account: String;
  Size: LongWord;
begin
  OperatorPage := CreateInputQueryPage(wpSelectTasks, 'Server operators',
    'Choose who can manage BigBrother without Windows administrator privileges.',
    'Members of BigBrother Operators can manage clients, publish signed updates, read server logs and start or stop the server. ' +
    'Enter one trusted Windows user or leave blank to keep existing membership. New members must sign out and back in.');
  OperatorPage.Add('Windows account (local username or DOMAIN\user):', False);
  Account := ExpandConstant('{param:OPERATOR|}');
  if (Account = '') and not WizardSilent and not RegValueExists(HKLM64, 'SOFTWARE\BigBrother\Server', 'OperatorsSID') then
  begin
    Size := 512;
    SetLength(Account, Size);
    if GetUserNameEx(2, Account, Size) then SetLength(Account, Size)
    else Account := '';
  end;
  OperatorPage.Values[0] := Account;
end;

function OperatorAccount: String;
begin
  Result := Trim(OperatorPage.Values[0]);
  if (Pos('"', Result) <> 0) or (Pos(#13, Result) <> 0) or (Pos(#10, Result) <> 0) or
     (Copy(Result, Length(Result), 1) = '\') then
    RaiseException('Invalid operator account name.');
end;

procedure CheckOperator;
var
  Account, Helper: String;
  Code: Integer;
begin
  Account := OperatorAccount;
  if Account = '' then Exit;
  Helper := ExpandConstant('{tmp}\{{app}\{#DaemonName}');
  if not Exec(Helper, '--check-operator "' + Account + '"', ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code) or
     (Code <> 0) then
    RaiseException('Cannot resolve Windows user "' + Account + '". Enter a local user or DOMAIN\user.');
end;
