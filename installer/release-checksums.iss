[Code]
function FetchReleaseChecksums(Tag: String; var Text: String): Boolean;
var
  Request: Variant;
  URL: String;
begin
  Result := False;
  URL := 'https://github.com/abaxoth0/BigBrother/releases/download/' + Tag + '/SHA256SUMS';
  Request := CreateOleObject('WinHttp.WinHttpRequest.5.1');
  Request.SetTimeouts(5000, 5000, 10000, 15000);
  Request.Open('GET', URL, False);
  Request.SetAutoLogonPolicy(2);
  Request.SetRequestHeader('User-Agent', 'BigBrother-Setup/{#ProductVersion}');
  Request.Send('');
  if Request.Status = 404 then Exit;
  if Request.Status <> 200 then
    RaiseException('GitHub returned HTTP ' + IntToStr(Request.Status) + ' for ' + Tag + '.');
  Text := Request.ResponseText;
  if (Length(Text) = 0) or (Length(Text) > 65536) then
    RaiseException('Invalid GitHub SHA256SUMS size.');
  Result := True;
end;

procedure CheckSetupChecksum;
var
  Text, Asset, Expected, Line, Digest, Name, Tag: String;
  Lines: TStringList;
  I, J: Integer;
begin
  Tag := 'v{#ProductVersion}';
  Asset := 'BigBrother-{#ProductVersion}-{#Product}-Setup.exe';
  Log('Verifying ' + Asset + ' against GitHub SHA256SUMS');
  if not FetchReleaseChecksums(Tag, Text) then
    if not FetchReleaseChecksums(Tag + '-beta', Text) then
      RaiseException('GitHub SHA256SUMS is not available for ' + Tag + '.');
  Expected := '';
  Lines := TStringList.Create;
  try
    Lines.Text := Text;
    for I := 0 to Lines.Count - 1 do
    begin
      Line := Lines[I];
      if Line = '' then Continue;
      if (Length(Line) < 67) or (Copy(Line, 65, 2) <> '  ') then
        RaiseException('Invalid SHA256SUMS format.');
      Digest := Lowercase(Copy(Line, 1, 64));
      for J := 1 to 64 do
        if Pos(Copy(Digest, J, 1), '0123456789abcdef') = 0 then
          RaiseException('Invalid SHA-256 digest.');
      Name := Copy(Line, 67, Length(Line));
      if Name = Asset then
      begin
        if Expected <> '' then RaiseException('Duplicate SHA-256 entry for ' + Asset);
        Expected := Digest;
      end;
    end;
  finally
    Lines.Free;
  end;
  if Expected = '' then RaiseException('Missing SHA-256 entry for ' + Asset);
  if Expected <> Lowercase(GetSHA256OfFile(ExpandConstant('{srcexe}'))) then
    RaiseException('The installer SHA-256 does not match the GitHub release.');
  Log('GitHub SHA-256 verified: ' + Asset);
end;
