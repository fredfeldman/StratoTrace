; StratoTrace installer (Inno Setup 6). Build it with installer\build-installer.ps1, which
; publishes the app, stages the decoders and their source, then compiles this script.
;
; Expects these defines from the command line:
;   AppVersion  - e.g. 1.0.0, taken from Directory.Build.props
;   StageDir    - the staged files: app\ (published app, with native\bin decoders) and licences

#ifndef AppVersion
  #error AppVersion is not defined: build with installer\build-installer.ps1
#endif
#ifndef StageDir
  #error StageDir is not defined: build with installer\build-installer.ps1
#endif

#define AppName "StratoTrace"
#define AppExe "StratoTrace.App.exe"

[Setup]
; Never change AppId: it is how Windows recognises an upgrade of the same app.
AppId={{EBDF3496-C831-4757-891B-C3334A9AB651}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCopyright=Copyright (C) 2026 Fredric Feldman
AppPublisher=Fredric Feldman
AppCopyright=Copyright (C) 2026 Fredric Feldman
; Installs for the current user only, with no administrator prompt: {autopf} is then
; %LOCALAPPDATA%\Programs and shortcuts go in the user's own Start menu. An all-users install
; is still possible from the command line with /ALLUSERS.
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\artifacts\installer
OutputBaseFilename=StratoTrace-{#AppVersion}-Setup
SetupIconFile=..\src\StratoTrace.App\Assets\StratoTrace.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
LicenseFile=..\LICENSE
InfoBeforeFile=before-install.txt

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#StageDir}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; Files from an earlier version that this one no longer ships.
Type: filesandordirs; Name: "{app}\native\bin"

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Licences"; Filename: "{app}\licenses"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; Settings, the sonde database, logs (%LOCALAPPDATA%\StratoTrace) and flights and recordings
; (Documents\StratoTrace) belong to the user and are left in place on uninstall.

[Code]
// Versions up to 1.0.1 installed for all users, with an administrator prompt. A per-user install
// cannot see or replace that one, so offer to remove it first; otherwise there would be two
// StratoTraces in the Start menu and the Apps list.
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{EBDF3496-C831-4757-891B-C3334A9AB651}_is1';

function AllUsersUninstaller(var Location: String): String;
var
  Command: String;
begin
  Result := '';
  if RegQueryStringValue(HKLM64, UninstallKey, 'UninstallString', Command) then
  begin
    Result := RemoveQuotes(Command);
    if not RegQueryStringValue(HKLM64, UninstallKey, 'InstallLocation', Location) then
      Location := ExtractFileDir(Result);
  end;
end;

function InitializeSetup(): Boolean;
var
  Uninstaller, Location: String;
  ResultCode: Integer;
begin
  Result := True;

  // A silent install can't ask, and must never remove another install (and raise an
  // administrator prompt) on its own.
  if IsAdminInstallMode() or WizardSilent() then
    Exit;

  Uninstaller := AllUsersUninstaller(Location);
  if (Uninstaller = '') or not FileExists(Uninstaller) then
    Exit;

  case MsgBox('An earlier StratoTrace is installed for all users in:' + #13#10 + Location + #13#10#13#10 +
              'This version installs just for you, with no administrator prompt. Remove the earlier one first?' + #13#10#13#10 +
              'Removing it asks for administrator permission this one time. Your settings, sonde history, ' +
              'flights and recordings are kept either way.' + #13#10#13#10 +
              'Yes: remove it, then continue.' + #13#10 +
              'No: keep it and install this one alongside.',
              mbConfirmation, MB_YESNOCANCEL) of
    IDYES:
      // ShellExec, not Exec: the old uninstaller asks for elevation itself.
      if not ShellExec('', Uninstaller, '/SILENT /NORESTART /SUPPRESSMSGBOXES', '', SW_SHOW, ewWaitUntilTerminated, ResultCode) then
        MsgBox('Could not remove the earlier StratoTrace (' + SysErrorMessage(ResultCode) + '). ' +
               'You can remove it later from Settings > Apps.', mbInformation, MB_OK);
    IDCANCEL:
      Result := False;
  end;
end;
