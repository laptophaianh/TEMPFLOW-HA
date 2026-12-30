#define MyAppName "TEMPFLOW HUD"
#define MyAppVersion "1.1.0"
#define MyAppExeName "TEMPFLOW.HUD.exe"
[Setup]
AppId={{B7257C65-6A15-4DA2-9D54-0C5E47D03C88}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={autopf}\TEMPFLOW HUD
DefaultGroupName=TEMPFLOW HUD
OutputDir=..\artifacts
OutputBaseFilename=TEMPFLOW-HUD-Setup-1.1.0
ArchitecturesInstallIn64BitMode=x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
[Icons]
Name: "{autoprograms}\TEMPFLOW HUD"; Filename: "{app}\TEMPFLOW.HUD.exe"
Name: "{autodesktop}\TEMPFLOW HUD"; Filename: "{app}\TEMPFLOW.HUD.exe"
[Run]
Filename: "{app}\TEMPFLOW.HUD.exe"; Description: "Launch TEMPFLOW HUD"; Flags: nowait postinstall skipifsilent