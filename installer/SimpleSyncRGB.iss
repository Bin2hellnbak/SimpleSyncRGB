#ifndef AppVersion
  #error Supply AppVersion via build.ps1
#endif
#ifndef Payload
  #error Supply Payload via build.ps1
#endif

[Setup]
AppId={{21D971E7-A1DA-481E-846F-22500CD4A353}
AppName=SimpleSyncRGB
AppVersion={#AppVersion}
AppPublisher=Bin2hellnbak
AppPublisherURL=https://github.com/Bin2hellnbak/SimpleSyncRGB
AppSupportURL=https://github.com/Bin2hellnbak/SimpleSyncRGB/issues
DefaultDirName={localappdata}\Programs\SimpleSyncRGB
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
UninstallDisplayIcon={app}\SimpleSyncRGB.exe
SetupIconFile=..\SimpleSyncRGB.ico
WizardStyle=modern
OutputBaseFilename=SimpleSyncRGB-Setup-x64
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=no
RestartApplications=no
SetupMutex=SimpleSyncRGB.Setup.5DBD4299
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription=SimpleSyncRGB for Windows

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\SimpleSyncRGB"; Filename: "{app}\SimpleSyncRGB.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\SimpleSyncRGB"; Filename: "{app}\SimpleSyncRGB.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\SimpleSyncRGB.exe"; Description: "Open SimpleSyncRGB"; Flags: nowait postinstall skipifsilent

[Code]
function RegisterWindowMessage(Name: String): Cardinal;
  external 'RegisterWindowMessageW@user32.dll stdcall';

function StopSimpleSyncRGB(): Boolean;
var
  I: Integer;
begin
  Result := True;
  if not CheckForMutexes('Local\SimpleSyncRGB.Lighting') then Exit;
  PostMessage($FFFF, RegisterWindowMessage('SimpleSyncRGB.Quit.5DBD4299'), 0, 0);
  for I := 1 to 60 do begin
    Sleep(100);
    if not CheckForMutexes('Local\SimpleSyncRGB.Lighting') then Exit;
  end;
  Result := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopSimpleSyncRGB() then
    Result := 'Please right-click the SimpleSyncRGB tray icon, select Exit and retry.';
end;

procedure UpdateStartup(Arg: String);
var
  Code: Integer;
begin
  if not Exec(ExpandConstant('{app}\SimpleSyncRGB.exe'), Arg, ExpandConstant('{app}'),
              SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then begin
    Log('Could not update SimpleSyncRGB startup. Exit code ' + IntToStr(Code));
    SuppressibleMsgBox('Windows could not update SimpleSyncRGB startup. Check Start at sign-in in SimpleSyncRGB or Windows Task Scheduler.', mbError, MB_OK, IDOK);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then UpdateStartup('--setup-startup');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then begin
    if not StopSimpleSyncRGB() then begin
      MsgBox('Exit SimpleSyncRGB from the tray and run uninstall again.', mbError, MB_OK);
      Abort;
    end;
    if FileExists(ExpandConstant('{app}\SimpleSyncRGB.exe')) then
      UpdateStartup('--cleanup-startup');
  end;
end;
