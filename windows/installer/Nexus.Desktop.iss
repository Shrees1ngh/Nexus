; Project Nexus — Windows Desktop Installer (Inno Setup 6)
; Per-user non-administrative install into %LocalAppData%\Programs\Nexus
; Preserves %LocalAppData%\Nexus (DPAPI identity/cert, SQLite pairings, settings) on upgrade & uninstall.

#define MyAppName "Nexus"
#define MyAppVersion "0.7.0"
#define MyAppPublisher "Nexus"
#define MyAppExeName "Nexus.Desktop.exe"
#ifndef PublishDir
  #define PublishDir "..\..\dist\windows\publish\Nexus.Desktop-win-x64"
#endif

[Setup]
AppId={{7B7E8E64-5D4B-4E12-9B2D-7F6D5A9D3F10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\Nexus
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir=..\..\dist\windows
OutputBaseFilename=Nexus-Windows-v{#MyAppVersion}-x64-Setup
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
Name: "explorershare"; Description: "Add 'Send with Nexus' to Explorer's context menu and Send to menu"; GroupDescription: "File sharing:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "firewallprivate"; Description: "Add Windows Firewall rules for Private networks (TCP 5443, UDP 5353, LocalSubnet only)"; GroupDescription: "Windows Firewall:"
Name: "firewallpublic"; Description: "Also allow on Public networks for mobile hotspots and USB tethering (LocalSubnet only)"; GroupDescription: "Windows Firewall:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "SHA256SUMS.txt"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
Type: files; Name: "{userappdata}\Microsoft\Windows\SendTo\Send with Nexus.lnk"; Tasks: not explorershare

[Icons]
Name: "{userappdata}\Microsoft\Windows\SendTo\Send with Nexus"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--share"; Tasks: explorershare
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Per-user Explorer file context menu ("Show more options" on Windows 11, top-level on Windows 10).
Root: HKCU; Subkey: "Software\Classes\*\shell\SendWithNexus"; ValueType: string; ValueName: ""; ValueData: "Send with Nexus"; Tasks: explorershare; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\SendWithNexus"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: explorershare
Root: HKCU; Subkey: "Software\Classes\*\shell\SendWithNexus\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --share ""%1"""; Tasks: explorershare
; Clean up only Nexus-owned per-user Run entry on uninstall (if enabled by user in Settings).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Nexus"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
function HasNexusFirewallRules(): Boolean;
var
  Code1, Code2, Code3, Code4: Integer;
begin
  Result :=
    (Exec('netsh.exe', 'advfirewall firewall show rule name="Project Nexus (TCP 5443 - Private)"', '', SW_HIDE, ewWaitUntilTerminated, Code1) and (Code1 = 0)) or
    (Exec('netsh.exe', 'advfirewall firewall show rule name="Project Nexus (UDP 5353 - Private)"', '', SW_HIDE, ewWaitUntilTerminated, Code2) and (Code2 = 0)) or
    (Exec('netsh.exe', 'advfirewall firewall show rule name="Project Nexus (TCP 5443 - Public)"', '', SW_HIDE, ewWaitUntilTerminated, Code3) and (Code3 = 0)) or
    (Exec('netsh.exe', 'advfirewall firewall show rule name="Project Nexus (UDP 5353 - Public)"', '', SW_HIDE, ewWaitUntilTerminated, Code4) and (Code4 = 0));
end;

procedure RunElevatedNetshScript(const ScriptBody: string);
var
  ScriptPath: string;
  ErrorCode: Integer;
begin
  ScriptPath := ExpandConstant('{tmp}\nexus-firewall.netsh');
  if SaveStringToFile(ScriptPath, ScriptBody, False) then
  begin
    ShellExec('runas', 'netsh.exe', '-f "' + ScriptPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ErrorCode);
    DeleteFile(ScriptPath);
  end;
end;

function BuildCleanupCommands(): string;
begin
  Result :=
    'advfirewall firewall delete rule name="Project Nexus (TCP 5443 - Private)"' + #13#10 +
    'advfirewall firewall delete rule name="Project Nexus (UDP 5353 - Private)"' + #13#10 +
    'advfirewall firewall delete rule name="Project Nexus (TCP 5443 - Public)"' + #13#10 +
    'advfirewall firewall delete rule name="Project Nexus (UDP 5353 - Public)"' + #13#10;
end;

procedure CleanupNexusFirewallRules();
begin
  if not HasNexusFirewallRules() then
    Exit;
  RunElevatedNetshScript(BuildCleanupCommands());
end;

procedure ApplyNexusFirewallRules();
var
  ExePath: string;
  Script: string;
begin
  if not (WizardIsTaskSelected('firewallprivate') or WizardIsTaskSelected('firewallpublic')) then
    Exit;

  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  Script := BuildCleanupCommands();

  if WizardIsTaskSelected('firewallprivate') then
  begin
    Script := Script +
      'advfirewall firewall add rule name="Project Nexus (TCP 5443 - Private)" dir=in action=allow program="' + ExePath + '" protocol=TCP localport=5443 remoteip=localsubnet edge=no profile=private' + #13#10 +
      'advfirewall firewall add rule name="Project Nexus (UDP 5353 - Private)" dir=in action=allow program="' + ExePath + '" protocol=UDP localport=5353 remoteip=localsubnet edge=no profile=private' + #13#10;
  end;

  if WizardIsTaskSelected('firewallpublic') then
  begin
    Script := Script +
      'advfirewall firewall add rule name="Project Nexus (TCP 5443 - Public)" dir=in action=allow program="' + ExePath + '" protocol=TCP localport=5443 remoteip=localsubnet edge=no profile=public' + #13#10 +
      'advfirewall firewall add rule name="Project Nexus (UDP 5353 - Public)" dir=in action=allow program="' + ExePath + '" protocol=UDP localport=5353 remoteip=localsubnet edge=no profile=public' + #13#10;
  end;

  RunElevatedNetshScript(Script);
end;

procedure UnregisterVirtualCameraIfPresent();
var
  ControlExe: string;
  DllPath: string;
  ResultCode: Integer;
  HasMachineRegistration: Boolean;
begin
  HasMachineRegistration := RegKeyExists(HKLM, 'SOFTWARE\ProjectNexus\VirtualCamera');
  ControlExe := ExpandConstant('{app}\Nexus.VirtualCamera.Control.exe');
  if FileExists(ControlExe) then
  begin
    if HasMachineRegistration then
    begin
      if not ShellExec('runas', ControlExe, 'remove', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
        Log('Elevated virtual camera removal declined or exited with code ' + IntToStr(ResultCode));
    end
    else
      Exec(ControlExe, 'remove', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;

  DllPath := ExpandConstant('{app}\Nexus.VirtualCamera.dll');
  if FileExists(DllPath) then
  begin
    if HasMachineRegistration then
    begin
      if not ShellExec('runas', ExpandConstant('{sys}\regsvr32.exe'), '/u /s "' + DllPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
        Log('Elevated virtual camera COM unregister declined or exited with code ' + IntToStr(ResultCode));
    end
    else
      Exec(ExpandConstant('{sys}\regsvr32.exe'), '/u /s "' + DllPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;

  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\CLSID\{11873CA2-6D74-49EB-9AFB-51400DB2E86F}');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not WizardIsTaskSelected('explorershare') then
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\*\shell\SendWithNexus');
    ApplyNexusFirewallRules();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    UnregisterVirtualCameraIfPresent();
  if CurUninstallStep = usPostUninstall then
    CleanupNexusFirewallRules();
end;
