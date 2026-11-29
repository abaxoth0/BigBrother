#define PayloadSource(str Dir, str Name) PayloadDir + "\" + (Dir == "GUI" ? "client-frontend\" : AddBackslash(Dir)) + Name
#define InstalledName(str Dir, str Name) (Dir == "" ? Name : StringChange(Dir, "\", "/") + "/" + Name)

[Files]
#define PayloadFile(str Dir, str Name) 'Source: "' + PayloadSource(Dir, Name) + '"; DestDir: "{app}' + (Dir == "" ? '' : '\' + Dir) + '"; Flags: ignoreversion'
#include "client-payload-files.iss"
#undef PayloadFile

[Code]
<event('CurStepChanged')>
procedure WriteClientPayloadInventory(Step: TSetupStep);
var
  Files: TStringList;
begin
  if Step <> ssPostInstall then Exit;
#ifdef UpdatePayload
  if ExpandConstant('{param:PAYLOADFORMAT|}') <> '2' then Exit;
#endif
  Files := TStringList.Create;
  try
#define PayloadFile(str Dir, str Name) "    Files.Add('" + LowerCase(GetSHA256OfFile(PayloadSource(Dir, Name))) + "' + #9 + '" + InstalledName(Dir, Name) + "');"
#include "client-payload-files.iss"
#undef PayloadFile
    if not SaveStringToFile(ExpandConstant('{app}\client-payload-v2.txt'), UTF8Encode(Files.Text), False) then
      RaiseException('Cannot write the client update file inventory.');
  finally
    Files.Free;
  end;
end;

#ifdef UpdatePayload
function SupportsUnversionedExtraction(): Boolean;
var
  Legacy, Packaged: TStringList;
begin
  Legacy := TStringList.Create;
  Packaged := TStringList.Create;
  try
#define LegacyHandle FileOpen(SourcePath + "client-payload-v1.txt")
#if !LegacyHandle
  #error Cannot read the frozen unversioned update layout
#endif
#sub AddLegacyName
  #define Name Trim(FileRead(LegacyHandle))
  #if Name != ""
    Legacy.Add('{#Name}');
  #endif
#endsub
#for {0; !FileEof(LegacyHandle); 0} AddLegacyName
#expr FileClose(LegacyHandle)
#define PayloadFile(str Dir, str Name) "    Packaged.Add('" + InstalledName(Dir, Name) + "');"
#include "client-payload-files.iss"
#undef PayloadFile
    Legacy.Sort;
    Packaged.Sort;
    Result := CompareText(Legacy.Text, Packaged.Text) = 0;
  finally
    Packaged.Free;
    Legacy.Free;
  end;
end;
#endif
