; The invisible part of the installer: copies the files, creates shortcuts and brings the uninstallation.
; It is driven by the window in Setup.cs, which starts it with /VERYSILENT. Built by Build-Installer.ps1.
#ifndef AppVersion
  #error AppVersion is missing
#endif
; Test version (-Test): its own name and ID, does not touch an installed WrenClip
#ifdef Test
  #define Name "WrenClip Test"
  #define Id "A2D4F0C1-7E35-4B8A-93C6-5F1E0B7D2842"
#else
  #define Name "WrenClip"
  #define Id "A2D4F0C1-7E35-4B8A-93C6-5F1E0B7D2841"
#endif

#ifdef Test
  #define SensorCheck "False and "
#else
  #define SensorCheck ""
#endif

[Setup]
AppId={{{#Id}}
AppName={#Name}
AppVersion={#AppVersion}
AppVerName={#Name}
AppPublisher=WrenClip
VersionInfoVersion={#AppVersion}
VersionInfoCopyright=(c) 2026 flomkk, based on LiteCap (c) 2026 fabianpriv4t. GNU GPL v3 with additional terms
DefaultDirName={localappdata}\Programs\{#Name}
DefaultGroupName={#Name}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.18362
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousTasks=no
; The windows pass /LOG and append it to their own log (Log.cs). Without them, e.g. unins000.exe started directly, it goes to %TEMP%
SetupLogging=yes
UninstallLogging=yes
UninstallDisplayIcon={app}\wrenclip.exe
UninstallDisplayName={#Name}
SetupIconFile=setup.ico
WizardStyle=modern dynamic
#ifdef Test
Compression=lzma2/fast
#else
Compression=lzma2/max
#endif
SolidCompression=yes
CloseApplications=no
RestartApplications=no
OutputDir={#OutDir}
OutputBaseFilename=payload

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
en.StillRunning=WrenClip is still running. Finish the recording, close WrenClip, then choose Retry.
de.StillRunning=WrenClip läuft noch. Beende die Aufnahme, schließe WrenClip und wähle dann Wiederholen.
en.RemoveSensor=Also remove the CPU temperature service?%n%nWindows will ask for administrator rights.
de.RemoveSensor=Auch den Dienst für die CPU-Temperatur entfernen?%n%nWindows fragt dafür nach Adminrechten.
en.SensorFailed=The CPU temperature service could not be removed. Everything else will be uninstalled.
de.SensorFailed=Der Dienst für die CPU-Temperatur ließ sich nicht entfernen. Alles andere wird deinstalliert.

[Tasks]
Name: "startmenu"; Description: "Start menu"
Name: "desktop"; Description: "Desktop"; Flags: unchecked

[InstallDelete]
; Leftovers of the previous version. Only if the folder really contains WrenClip
Type: filesandordirs; Name: "{app}\sensor"; Check: IsWrenClipFolder
Type: filesandordirs; Name: "{app}\recorder"; Check: IsWrenClipFolder
Type: files; Name: "{app}\msvcp140.dll"; Check: IsWrenClipFolder
Type: files; Name: "{app}\vcruntime140.dll"; Check: IsWrenClipFolder
Type: files; Name: "{app}\vcruntime140_1.dll"; Check: IsWrenClipFolder
; Last: IsWrenClipFolder recognizes the installation by this folder
Type: filesandordirs; Name: "{app}\settings"; Check: IsWrenClipFolder
Type: files; Name: "{userprograms}\{#Name}.lnk"; Tasks: not startmenu
Type: files; Name: "{userdesktop}\{#Name}.lnk"; Tasks: not desktop

[Files]
Source: "{#Package}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#OutDir}\WrenClip-Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#Name}"; Filename: "{app}\wrenclip.exe"; WorkingDir: "{app}"; Tasks: startmenu
Name: "{userdesktop}\{#Name}"; Filename: "{app}\wrenclip.exe"; WorkingDir: "{app}"; Tasks: desktop

[Code]
const
  WM_CLOSE = $10;
  ProgressMessage = $8001;  // WM_APP + 1, see Setup.cs
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function PostMessageW(Wnd: HWND; Msg: UINT; WParam, LParam: Longint): BOOL; external 'PostMessageW@user32.dll stdcall';

var
  ProgressWindow: Integer;

function IsWrenClipFolder: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\wrenclip.exe')) and 
            (FileExists(ExpandConstant('{app}\settings\wrenclip.exe')) or FileExists(ExpandConstant('{app}\settings\wrenclip-settings.exe')));
end;

function Running: Boolean;
begin
#ifdef Test
  Result := False;
#else
  Result := CheckForMutexes('Local\WrenClip.SingleInstance,Local\WrenClip.Settings,Local\WrenClip.ShotHost,Local\WrenClip.Main');
#endif
end;

procedure InitializeWizard;
begin
  ProgressWindow := StrToIntDef(ExpandConstant('{param:PROGRESSWND|0}'), 0);
end;

{ Second safeguard: the window before this has already closed WrenClip }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if Running then Result := CustomMessage('StillRunning') else Result := '';
  if Result <> '' then Log('WrenClip is still running, nothing is installed') else Log('WrenClip is not running');
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  if (ProgressWindow <> 0) and (MaxProgress > 0) then
    PostMessageW(ProgressWindow, ProgressMessage, Round(1000.0 * CurProgress / MaxProgress), 0);
end;

{ The Windows settings should open the window in the WrenClip design instead of the plain one from Inno Setup }
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    if not RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{{#Id}}_is1', 'UninstallString',
                               '"' + ExpandConstant('{app}') + '\WrenClip-Uninstall.exe"') then
      Log('Uninstall entry could not be changed, Windows will open the plain uninstaller');
end;

{ Asks WrenClip to close. A recording or clip is written completely, nothing is killed }
function CloseWrenClip: Boolean;
var
  Wnd: HWND;
  I, Code: Integer;
begin
  Wnd := FindWindowByClassName('WrenClipCoreWindow');
  if Wnd = 0 then Wnd := FindWindowByClassName('WrenClipMainWindow');
  if Running then Log(Format('WrenClip is running, asking window %d to close', [Wnd])) else Log('WrenClip is not running');
  if Running and (Wnd <> 0) then PostMessageW(Wnd, WM_CLOSE, 0, 0);
  for I := 0 to 59 do begin
    if not Running then break;
    { Only the user interface: the main process has the same name but does not load WPF }
    if I mod 6 = 0 then Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM wrenclip.exe /FI "MODULES eq wpfgfx_cor3.dll"', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(500);
  end;
  Result := not Running;
  if not Result then Log('WrenClip is still running after 30 seconds');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command, Sensor: String;
  Code: Integer;
begin
  if CurUninstallStep <> usUninstall then exit;
  while not CloseWrenClip do
    if SuppressibleMsgBox(CustomMessage('StillRunning'), mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then Abort;

  { Remove autostart only if it belongs to this installation }
  if RegQueryStringValue(HKCU, RunKey, 'WrenClip', Command) and (Pos(Lowercase(ExpandConstant('{app}\wrenclip.exe')), Lowercase(Command)) > 0) then
    if RegDeleteValue(HKCU, RunKey, 'WrenClip') then Log('Autostart entry removed') else Log('Autostart entry could not be removed')
  else
    Log('No autostart entry of this installation');

  Sensor := ExpandConstant('{app}\sensor\wrenclip-sensor.exe');
  if {#SensorCheck}RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\WrenClipSensor') and FileExists(Sensor) then begin
    Log('CPU temperature service is present');
    if SuppressibleMsgBox(CustomMessage('RemoveSensor'), mbConfirmation, MB_YESNO, IDNO) = IDYES then
      if not ShellExec('runas', Sensor, '--remove', '', SW_HIDE, ewWaitUntilTerminated, Code) or ((Code <> 0) and (Code <> 3010)) then begin
        Log(Format('CPU temperature service not removed, code %d', [Code]));
        SuppressibleMsgBox(CustomMessage('SensorFailed'), mbError, MB_OK, IDOK);
      end;
  end;
end;
