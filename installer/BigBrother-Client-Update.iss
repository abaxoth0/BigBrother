#define Product "Client"
#define UpdatePayload
#include "version.iss"
#ifndef PayloadDir
  #define PayloadDir SourcePath + "..\dist"
#endif
#include "payload-version.iss"

[Setup]
AppId=BigBrother.Client.Update.Payload
AppName=BigBrother Client Update
AppVersion={#ProductVersion}
DefaultDirName={tmp}\BigBrotherUpdatePayload
UsePreviousAppDir=no
Uninstallable=no
CreateUninstallRegKey=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist\installers
OutputBaseFilename=BigBrother-{#ProductVersion}-Client-Update
#include "compression.iss"
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
CloseApplications=no
RestartApplications=no

#include "client-payload.iss"

[Code]
function GetDriveType(RootPath: String): LongWord;
  external 'GetDriveTypeW@kernel32.dll stdcall';
function GetFileAttributes(Path: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function LocalPath(Path: String): Boolean;
begin
  Result := False;
  if (Length(Path) < 3) or (Copy(Path, 2, 2) <> ':\') then Exit;
  if GetDriveType(Copy(Path, 1, 3)) <> 3 then Exit;
  while Length(Path) > 3 do
  begin
    if (GetFileAttributes(Path) and $400) <> 0 then Exit;
    Path := ExtractFileDir(Path);
  end;
  Result := True;
end;

function InitializeSetup(): Boolean;
var
  Format: String;
begin
  Format := ExpandConstant('{param:PAYLOADFORMAT|}');
  Result := IsAdmin and LocalPath(ExpandConstant('{srcexe}')) and
    (ExpandConstant('{param:EXTRACTONLY|}') = '1') and
    LocalPath(ExpandConstant('{param:DIR|}'));
  if Result and (Format <> '') and (Format <> '2') then
  begin
    Log('Unsupported update payload format: ' + Format);
    Result := False;
  end;
  if Result and (Format = '') and not SupportsUnversionedExtraction() then
  begin
    Log('The installed updater needs the compatibility release before it can extract this package.');
    Result := False;
  end;
end;
