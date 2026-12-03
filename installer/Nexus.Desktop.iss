; Project Nexus — Windows Desktop Installer (Inno Setup 6)
; Per-user non-administrative install into %LocalAppData%\Programs\Nexus
; Preserves %LocalAppData%\Nexus (DPAPI identity/cert, SQLite pairings, settings) on upgrade & uninstall.

#define MyAppName "Project Nexus"
#define MyAppVersion "0.5.4"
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
Name: "explorershare"; Description: "Show Nexus in Explorer's Send to menu"; GroupDescription: "File sharing:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "firewallprivate"; Description: "Add Windows Firewall rules for Private networks (TCP 5443, UDP 5353, LocalSubnet only)"; GroupDescription: "Windows Firewall:"
Name: "firewallpublic"; Description: "Also allow on Public networks for mobile hotspots and USB tethering (LocalSubnet only)"; GroupDescription: "Windows Firewall:"; Flags: unchecked

[Files]
Source: "..\dist\Nexus.Desktop-win-x64\*"; DestDir: "{app}"; Excludes: "SHA256SUMS.txt"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
Type: files; Name: "{userappdata}\Microsoft\Windows\SendTo\Send with Nexus.lnk"; Tasks: not explorershare

[Icons]
Name: "{userappdata}\Microsoft\Windows\SendTo\Send with Nexus"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--share"; Tasks: explorershare
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Clean up only Nexus-owned per-user Run entry on uninstall (if enabled by user in Settings).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Nexus"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure RunElevatedNetsh(const Args: string);
var
  ErrorCode: Integer;
begin
  ShellExec('runas', 'netsh.exe', Args, '', SW_HIDE, ewWaitUntilTerminated, ErrorCode);
end;

procedure CleanupNexusFirewallRules();
begin
  RunElevatedNetsh('advfirewall firewall delete rule name="Project Nexus (TCP 5443 - Private)"');
  RunElevatedNetsh('advfirewall firewall delete rule name="Project Nexus (UDP 5353 - Private)"');
  RunElevatedNetsh('advfirewall firewall delete rule name="Project Nexus (TCP 5443 - Public)"');
  RunElevatedNetsh('advfirewall firewall delete rule name="Project Nexus (UDP 5353 - Public)"');
end;

procedure ApplyNexusFirewallRules();
var
  ExePath: string;
begin
  if not (WizardIsTaskSelected('firewallprivate') or WizardIsTaskSelected('firewallpublic')) then
    Exit;

  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  CleanupNexusFirewallRules();

  if WizardIsTaskSelected('firewallprivate') then
  begin
    RunElevatedNetsh('advfirewall firewall add rule name="Project Nexus (TCP 5443 - Private)" dir=in action=allow program="' + ExePath + '" protocol=TCP localport=5443 remoteip=localsubnet edge=no profile=private');
    RunElevatedNetsh('advfirewall firewall add rule name="Project Nexus (UDP 5353 - Private)" dir=in action=allow program="' + ExePath + '" protocol=UDP localport=5353 remoteip=localsubnet edge=no profile=private');
  end;

  if WizardIsTaskSelected('firewallpublic') then
  begin
    RunElevatedNetsh('advfirewall firewall add rule name="Project Nexus (TCP 5443 - Public)" dir=in action=allow program="' + ExePath + '" protocol=TCP localport=5443 remoteip=localsubnet edge=no profile=public');
    RunElevatedNetsh('advfirewall firewall add rule name="Project Nexus (UDP 5353 - Public)" dir=in action=allow program="' + ExePath + '" protocol=UDP localport=5353 remoteip=localsubnet edge=no profile=public');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    ApplyNexusFirewallRules();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    CleanupNexusFirewallRules();
end;
