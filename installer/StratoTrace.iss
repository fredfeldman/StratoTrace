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
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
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
