; Voyager Remote Access — Inno Setup 6 Windows Installer Script
; Produces a signed Windows installer for Voyager.Agent (Windows Service) + Voyager.Desktop (UI & Tray).

#define MyAppName "Voyager Remote Access"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Voyager Remote Access"

[Setup]
AppId={{8D6E7B9C-4E31-4C5E-9A11-7C1A2F8B4100}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\VoyagerRemoteAccess
DefaultGroupName={#MyAppName}
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
PrivilegesRequired=admin
OutputBaseFilename=VoyagerRemoteAccessSetup-{#MyAppVersion}
; Uncomment and configure SignTool for release signing:
; SignTool=signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $f

[Files]
Source: "..\publish\agent\*"; DestDir: "{app}\agent"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\publish\desktop\*"; DestDir: "{app}\desktop"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Voyager Remote Access"; Filename: "{app}\desktop\Voyager.Desktop.exe"
Name: "{autodesktop}\Voyager Remote Access"; Filename: "{app}\desktop\Voyager.Desktop.exe"

[Run]
Filename: "sc.exe"; Parameters: "create VoyagerRemoteAgent binPath= ""{app}\agent\Voyager.Agent.exe"" start= auto DisplayName= ""Voyager Remote Access Agent"""; Flags: runhidden waituntilterminated
Filename: "sc.exe"; Parameters: "failure VoyagerRemoteAgent reset= 86400 actions= restart/5000/restart/10000/restart/30000"; Flags: runhidden waituntilterminated
Filename: "sc.exe"; Parameters: "start VoyagerRemoteAgent"; Flags: runhidden waituntilterminated
Filename: "{app}\desktop\Voyager.Desktop.exe"; Description: "Launch Voyager Remote Access"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "sc.exe"; Parameters: "stop VoyagerRemoteAgent"; Flags: runhidden waituntilterminated
Filename: "sc.exe"; Parameters: "delete VoyagerRemoteAgent"; Flags: runhidden waituntilterminated
