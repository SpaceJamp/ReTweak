; ReTweak's Windows installer: the self-contained build of the app and the CLI into Program Files, where only administrators
; can change it (ReTweak runs as administrator). Built by .github/workflows/release.yml for each GitHub release; locally:
;   dotnet publish src/ReTweak.App -c Release -r win-x64 --self-contained true -o artifacts/publish
;   dotnet publish src/ReTweak.Cli -c Release -r win-x64 --self-contained true -o artifacts/publish
;   ISCC /DBuild=<git rev-list --count HEAD> tools/installer/ReTweak.iss
; Works with Inno Setup 6.3 and 7.

#ifndef Build
  #define Build "0"
#endif

[Setup]
AppId={{A5AAC9DB-ECB3-47FB-BD02-B682E72E075B}
AppName=ReTweak
AppVersion={#Build}
AppVerName=ReTweak build {#Build}
AppPublisher=SpaceJamp
AppPublisherURL=https://github.com/SpaceJamp/ReTweak
AppUpdatesURL=https://github.com/SpaceJamp/ReTweak/releases
; Program Files only: a folder the user picks could be one anything running as them can change, and an elevated app
; started from there is theirs to replace (the same reason tools\install.ps1 has no folder choice).
DefaultDirName={autopf}\ReTweak
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile=..\..\LICENSE
SetupIconFile=..\..\src\ReTweak.App\Assets\ReTweak.ico
UninstallDisplayIcon={app}\ReTweak.exe
OutputDir=..\..\artifacts\installer
OutputBaseFilename=ReTweak-setup-b{#Build}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; ReTweak is closed below, the way its tray menu does, so it hands the fans back to the driver first.
CloseApplications=no

[InstallDelete]
; Debug symbols a tools\install.ps1 install left (101 MB, mostly SkiaSharp's): this installer ships none, so it clears them.
Type: files; Name: "{app}\*.pdb"

[Files]
Source: "..\..\artifacts\publish\*"; DestDir: "{app}"; Excludes: "*.pdb,install-manifest.txt"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{commonprograms}\ReTweak"; Filename: "{app}\ReTweak.exe"; WorkingDir: "{app}"; Comment: "GPU monitoring, connector safety and fan control"

[UninstallRun]
; Start with Windows' logon task runs the installed copy at highest privileges: it goes with it.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ReTweak /F"; Flags: runhidden; RunOnceId: "RemoveLogonTask"

[Code]
const
  TrayWindow = 'ReTweak.TrayWindow';
  ExitMessage = $8003; // what the tray menu's Exit posts: ReTweak hands the fans back, then exits

// Asks a running ReTweak to exit and waits up to 30 s for its window to go. True when it's gone.
function CloseReTweak: Boolean;
var
  Window: HWND;
  I: Integer;
begin
  Window := FindWindowByClassName(TrayWindow);
  if Window <> 0 then
  begin
    PostMessage(Window, ExitMessage, 0, 0);
    for I := 1 to 60 do
    begin
      if FindWindowByClassName(TrayWindow) = 0 then Break;
      Sleep(500);
    end;
    Sleep(1000); // the window goes just before the process: let it finish exiting
  end;
  Result := FindWindowByClassName(TrayWindow) = 0;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if not CloseReTweak then
    Result := 'ReTweak is still running. Exit it from its tray icon, then run setup again.';
end;

function InitializeUninstall: Boolean;
begin
  Result := CloseReTweak;
  if not Result then
    MsgBox('ReTweak is still running. Exit it from its tray icon, then uninstall again.', mbError, MB_OK);
end;

// Started through Start with Windows' task when it runs this copy (as administrator, without the installer's environment),
// else directly, minimized to the tray.
procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep <> ssPostInstall then Exit;
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
              // Modules only from PowerShell's own folder: as administrator, ScheduledTasks auto-loaded from your Documents first.
              '-NoProfile -NonInteractive -Command "$env:PSModulePath = $PSHOME + ''\Modules''; $t = Get-ScheduledTask -TaskName ReTweak -TaskPath ''\'' -ErrorAction SilentlyContinue; ' +
              'if ($t -and $t.Actions[0].Execute -eq ''' + ExpandConstant('{app}\ReTweak.exe') + ''') { Start-ScheduledTask -TaskName ReTweak -TaskPath ''\''; exit 0 } exit 1"',
              '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    Exec(ExpandConstant('{app}\ReTweak.exe'), '--minimized', ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, Code);
end;
