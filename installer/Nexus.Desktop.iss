; Project Nexus — Windows Desktop Installer (Inno Setup 6)
; Per-user non-administrative install into %LocalAppData%\Programs\Nexus
; Preserves %LocalAppData%\Nexus (DPAPI identity/cert, SQLite pairings, settings) on upgrade & uninstall.

#define MyAppName "Project Nexus"
#define MyAppVersion "0.4.0"
#define MyAppPublisher "Project Nexus"
#define MyAppExeName "Nexus.Desktop.exe"

[Setup]
AppId={{7B7E8E64-5D4B-4E12-9B2D-7F6D5A9D3F10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\Nexus
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir=..\dist\installer
OutputBaseFilename=ProjectNexus-Setup-{#MyAppVersion}-win-x64
SetupIconFile=..\src\Nexus.Desktop\Assets\nexus.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\Nexus.Desktop-win-x64\*"; DestDir: "{app}"; Excludes: "SHA256SUMS.txt"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Clean up only Nexus-owned per-user Run entry on uninstall (if enabled by user in Settings).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Nexus"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
