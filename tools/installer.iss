; Inno Setup script for the Forge for Windows installer.
;
; It installs the same way tools\install.ps1 does: for the current user only, with no
; admin rights, into %LOCALAPPDATA%\Programs\ForgeForWindows, with a Start menu shortcut.
; Either one updates an install made by the other. Uninstalling (Settings > Apps) removes
; the app, its shortcut and its start-up entry, and keeps settings and stored tokens,
; like tools\uninstall.ps1 without -Purge.
;
; Built by .github/workflows/release.yml; by hand, after a publish:
;   iscc /DAppVersion=1.2.3 /DArch=x64 /DSourceDir=..\publish\win-x64 tools\installer.iss
;
; The app updates itself by downloading a newer release's setup and running it with
;   /SILENT /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /RELAUNCH=1
; RELAUNCH starts the app again when the install is done (see [Run] and Relaunch below), and
; also when it failed, after saying so (see DeinitializeSetup below). It is always the NEW release's
; setup that runs, started by the old release's app, so what is here applies from the first update on.
;
; Test only: /DFailForTest builds a setup whose PrepareToInstall fails (tools\update-feed.ps1 -FailSetup).
; Release builds never define it.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-" + Arch
#endif

#define AppName "Forge for Windows"
#define AppExe "ForgeForWindows.exe"
#define AppDir "{localappdata}\Programs\ForgeForWindows"
#define ReleasesUrl "https://github.com/acobrerosf/forge-for-windows/releases"

[Setup]
; Never change the AppId: Windows matches upgrades and the uninstaller by it.
AppId={{36546F5F-1EAE-48B9-9B7B-0676EF749A0C}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=acobrerosf
AppPublisherURL=https://github.com/acobrerosf/forge-for-windows
AppSupportURL=https://github.com/acobrerosf/forge-for-windows/issues
AppUpdatesURL={#ReleasesUrl}
DefaultDirName={#AppDir}
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.19041
OutputDir=..\dist
OutputBaseFilename=ForgeForWindows-{#AppVersion}-{#Arch}-setup
SetupIconFile=..\Forge.App\Assets\forge.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
LicenseFile=..\LICENSE
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; The tray app holds its files open; close it rather than ask the user to.
CloseApplications=force
RestartApplications=no

[InstallDelete]
; Like the script's mirror copy: files a newer version no longer ships don't linger.
; Only the program folder; settings and tokens live elsewhere.
Type: filesandordirs; Name: "{app}\*"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; The same shortcut tools\install.ps1 makes, so the two never leave two entries.
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Comment: "Laravel Forge in the tray"

[Registry]
; The app writes this value itself when "Start with Windows" is on; only remove it on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "ForgeForWindows"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\{#AppExe}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent
; The app's own updater runs the setup with /SILENT ... /RELAUNCH=1 after quitting itself: start it again
; afterwards, in the tray. (The entry above is skipped in silent installs.)
Filename: "{app}\{#AppExe}"; Parameters: "--background"; Flags: nowait; Check: Relaunch

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden; RunOnceId: "StopForge"

[Code]
var
  // Set once the files are in place; still False in DeinitializeSetup when the install failed.
  Installed: Boolean;

// /RELAUNCH=1 on the command line: set by the in-app updater, never by a person running the setup.
function Relaunch: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then Installed := True;
end;

// An update started by the app that failed (a full disk, a locked file): the app has quit for it and
// /SUPPRESSMSGBOXES hid the error, so say so (MsgBox isn't suppressed).
// - Before [InstallDelete] (in PrepareToInstall, say) the old version is still there: start it again.
// - After it, the app's folder was emptied and the copy failed, so there is no app left to start:
//   offer to run this same setup again, interactively, so the user sees what goes wrong. It is still
//   in the app's updates folder, already checked against its checksum.
// A setup that dies before any of this runs can't say anything; the app notices at its next start
// (Updater.ReadHandoff) and says the update didn't finish.
procedure DeinitializeSetup;
var
  App: String;
  Code: Integer;
begin
  if not Relaunch or Installed then Exit;
  App := ExpandConstant('{#AppDir}\{#AppExe}');
  if FileExists(App) then
  begin
    MsgBox('{#AppName} could not be updated to {#AppVersion}.' + #13#10#13#10 +
      'Try Restart and update again later, or download the setup from {#ReleasesUrl}', mbError, MB_OK);
    Exec(App, '--background', ExtractFileDir(App), SW_SHOWNORMAL, ewNoWait, Code);
  end
  else if MsgBox('{#AppName} could not be updated to {#AppVersion} and needs to be installed again. Run the setup now?' + #13#10#13#10 +
    'You can also download it from {#ReleasesUrl}', mbError, MB_YESNO) = IDYES then
    Exec(ExpandConstant('{srcexe}'), '', ExtractFileDir(ExpandConstant('{srcexe}')), SW_SHOWNORMAL, ewNoWait, Code);
end;

// A running copy (the one tools\install.ps1 started, say) is stopped before files are replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(800);
#ifdef FailForTest
  Result := 'Test failure';
#else
  Result := '';
#endif
end;
