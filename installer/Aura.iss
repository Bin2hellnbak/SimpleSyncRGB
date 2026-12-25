[Setup]
AppId={{A16B7678-A58F-4C06-9AA7-6227A1E4D551}
AppName=DeskLink Aura
AppVersion={#AppVersion}
AppPublisher=Bin2hellnbak
DefaultDirName={commonpf64}\DeskLink Aura
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputBaseFilename=SimpleSyncRGB-Aura-Setup
SetupIconFile=..\SimpleSyncRGB.ico
SetupMutex=DeskLink.Aura.Setup
CloseApplications=no
RestartApplications=no
WizardStyle=modern
Compression=lzma2/fast

[Files]
Source: "{#Payload}\DeskLinkAura.exe"; DestDir: "{app}"; Flags: ignoreversion

[UninstallDelete]
Type: files; Name: "{app}\owner.sid"

[Code]
function SC(Args: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

var
  Upgrading: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Image: String;
begin
  Result := '';
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{commonpf64}\DeskLink Aura')) <> 0 then
    Result := 'DeskLink Aura must be installed in Program Files.'
  else if SC('query DeskLinkAura') then begin
    if not RegQueryStringValue(HKLM64, 'SYSTEM\CurrentControlSet\Services\DeskLinkAura', 'ImagePath', Image)
       or (CompareText(Image, '"' + ExpandConstant('{app}\DeskLinkAura.exe') + '"') <> 0)
       or not FileExists(ExpandConstant('{app}\owner.sid')) then begin
      Result := 'Unexpected DeskLink Aura installation. Check the service path.';
      Exit;
    end;
    Upgrading := True;
    SC('stop DeskLinkAura');
    Sleep(3500);
  end;
end;

procedure CurStepChanged(Step: TSetupStep);
var
  Code: Integer;
  Host: String;
begin
  if Step <> ssPostInstall then Exit;
  if not Upgrading then begin
    Host := ExpandConstant('{app}\DeskLinkAura.exe');
    if not Exec(Host, '--owner', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
      RaiseException('Cannot restrict the lighting pipe to this account.');
    if not SC('create DeskLinkAura binPath= "\"' + Host + '\"" start= auto DisplayName= "DeskLink Aura"') then
      RaiseException('Could not register DeskLink Aura.');
  end;
  if not SC('failure DeskLinkAura reset= 3600 actions= restart/15000/restart/60000/restart/120000') then begin
    if Upgrading then SC('start DeskLinkAura') else SC('delete DeskLinkAura');
    RaiseException('Could not configure automatic Aura recovery.');
  end;
  if not SC('start DeskLinkAura') then begin
    if not Upgrading then SC('delete DeskLinkAura');
    RaiseException('Could not start DeskLink Aura.');
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if Step = usUninstall then begin
    SC('stop DeskLinkAura');
    Sleep(1200);
    SC('delete DeskLinkAura');
  end;
end;
