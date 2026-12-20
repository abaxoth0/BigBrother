#define Product "Client"
#define NotificationCLSID "2172F3A2-9073-4665-9BA2-B503F7083176"
#define NotificationProtocol "bigbrother-client"
#define ProductName "BigBrother Client"
#define InstallFolder "BigBrother"
#define ClientAppId "23D8A0D8-6A0C-4D53-80D8-050C4CD2C1AB"
#define DaemonName "BigBrother Client Daemon.exe"
#define ServiceName "BigBrother Client"
#define ServiceExe "BigBrother Client Daemon.exe"
#include "version.iss"
#ifndef PayloadDir
  #define PayloadDir SourcePath + "..\dist"
#endif
#include "payload-version.iss"

[Setup]
AppId={{{#ClientAppId}}
AppName={#ProductName}
SetupMutex=Global\BigBrother.Client.Setup
AppVersion={#ProductVersion}
DefaultDirName={code:DefaultInstallDir}
DefaultGroupName={#ProductName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist\installers
OutputBaseFilename=BigBrother-{#ProductVersion}-{#Product}-Setup
SetupIconFile=..\assets\icons\BigBrother_Client_Frontend.ico
UninstallDisplayIcon={app}\GUI\BigBrother {#Product}.exe
#include "compression.iss"
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

#include "client-payload.iss"

[Dirs]
Name: "{userappdata}\BigBrother\logs"

[Icons]
Name: "{group}\BigBrother Maintenance"; Filename: "{app}\Maintenance\BigBrother Maintenance.exe"; WorkingDir: "{app}\Maintenance"
Name: "{autodesktop}\{#ProductName}"; Filename: "{app}\GUI\BigBrother {#Product}.exe"; WorkingDir: "{app}\GUI"
Name: "{group}\{#ProductName}"; Filename: "{app}\GUI\BigBrother {#Product}.exe"; WorkingDir: "{app}\GUI"; AppUserModelID: "BigBrother.{#Product}"; AppUserModelToastActivatorCLSID: "{#NotificationCLSID}"

[UninstallDelete]
Type: files; Name: "{app}\client-payload-v2.txt"
Type: filesandordirs; Name: "{app}\config"
Type: filesandordirs; Name: "{app}\logs"
Type: files; Name: "{app}\client_sigkey.key"
Type: files; Name: "{app}\whitelist.txt"

[Registry]
Root: HKLM; Subkey: "Software\Classes\AppUserModelId\BigBrother.{#Product}"; ValueType: string; ValueName: "DisplayName"; ValueData: "{#ProductName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\AppUserModelId\BigBrother.{#Product}"; ValueType: string; ValueName: "CustomActivator"; ValueData: "{{{#NotificationCLSID}}"
Root: HKLM; Subkey: "Software\Classes\{#NotificationProtocol}"; ValueType: string; ValueData: "URL:{#ProductName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\{#NotificationProtocol}"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKLM; Subkey: "Software\Classes\{#NotificationProtocol}\shell\open\command"; ValueType: string; ValueData: """{app}\BigBrother Notifications.exe"" --open {#Product} ""%1"""

#include "service-code.iss"

[Code]
var
  PreviousTransactions: String;

<event('PrepareToInstall')>
function RememberUpdateTransactions(var NeedsRestart: Boolean): String;
var
  Root, Journal: String;
  Entry: TFindRec;
begin
  Result := '';
  PreviousTransactions := '';
  Root := ExpandConstant('{commonappdata}\BigBrotherClientUpdates\');
  RequirePlainPath(Root);
  if FindFirst(Root + '*', Entry) then
  try
    repeat
      if ((Entry.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
         (Length(Entry.Name) = 32) then
      begin
        Journal := Root + Entry.Name + '\transaction.json';
        RequirePlainPath(Journal);
        if FileExists(Journal) then
          PreviousTransactions := PreviousTransactions + Entry.Name + '=' + GetSHA256OfFile(Journal) + #10;
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;

<event('CurStepChanged')>
procedure RecordCompletedClientSetup(Step: TSetupStep);
begin
  if (Step = ssDone) and not PostInstallFailed then
    if not RegWriteStringValue(HKLM64,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{{#ClientAppId}}_is1',
      'PreviousUpdateTransactions', PreviousTransactions) then
      RaiseException('Cannot record completed client update recovery.');
end;
