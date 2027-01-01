#define V "1.2.1"
[Setup]
AppId={{6B0F2B0E-6C1D-4E57-9C0B-3B7E5D1E9A42}
AppName=S3 Drive
AppVersion={#V}
AppPublisher=S3 Drive
DefaultDirName={autopf}\S3 Drive
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=S3DriveSetup
SetupIconFile=..\src\App\app.ico
UninstallDisplayIcon={app}\S3Drive.exe
Compression=lzma2
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMANumBlockThreads=4
WizardStyle=modern
; The tray app hides on close, so it is stopped explicitly below.
CloseApplications=no

[Files]
Source: "..\vendor\winfsp.msi"; Flags: dontcopy
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\S3 Drive"; Filename: "{app}\S3Drive.exe"

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "S3Drive"; ValueData: """{app}\S3Drive.exe"" --tray"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\S3Drive.exe"; Description: "Open S3 Drive"; Flags: postinstall nowait skipifsilent runasoriginaluser

[Code]
function Exec2(const Exe, Params: String): Integer;
begin
  if not Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then Result := -1;
end;

function Sc(const Params: String): Integer;
begin
  Result := Exec2(ExpandConstant('{sys}\sc.exe'), Params);
end;

{ net stop waits until the service has unmounted its drives; sc stop does not. }
procedure StopEverything;
begin
  Exec2(ExpandConstant('{sys}\taskkill.exe'), '/F /IM S3Drive.exe');
  Exec2(ExpandConstant('{sys}\net.exe'), 'stop S3Drive');
end;

function WinFspInstalled: Boolean;
var Dir: String;
begin
  Result := RegQueryStringValue(HKLM32, 'SOFTWARE\WinFsp', 'InstallDir', Dir) and DirExists(Dir);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Code: Integer;
begin
  Result := '';
  StopEverything;
  if not WinFspInstalled then
  begin
    ExtractTemporaryFile('winfsp.msi');
    Code := Exec2(ExpandConstant('{sys}\msiexec.exe'), '/i "' + ExpandConstant('{tmp}\winfsp.msi') + '" /qn /norestart');
    { 3010: installed, a restart is recommended but not needed for a first install }
    if (Code <> 0) and (Code <> 3010) then
      Result := 'WinFsp, the driver that makes drives possible, could not be installed (code ' + IntToStr(Code) + ').';
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var Bin: String;
begin
  if CurStep <> ssPostInstall then exit;
  Bin := '"\"' + ExpandConstant('{app}\service\S3Drive.Service.exe') + '\""';
  if Sc('query S3Drive') = 1060 then
  begin
    if Sc('create S3Drive binPath= ' + Bin + ' start= auto DisplayName= "S3 Drive"') <> 0 then
      RaiseException('The S3 Drive service could not be created.');
  end
  else
    Sc('config S3Drive binPath= ' + Bin + ' start= auto');
  Sc('description S3Drive "Mounts S3 and MinIO buckets as drives."');
  Sc('failure S3Drive reset= 86400 actions= restart/5000/restart/30000/restart/60000');
  if Sc('start S3Drive') <> 0 then
    MsgBox('The S3 Drive service could not be started. Open S3 Drive and choose Start service.', mbError, MB_OK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopEverything;
    Sc('delete S3Drive');
  end;
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox('Also delete the saved drives, keys and cache?' + #13#10#13#10 +
        'Files that were not uploaded yet would be lost.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\S3Drive'), True, True, True);
end;
