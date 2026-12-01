[Setup]
AppId=WB-Dropp
AppName=WB Dropp
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\WB Dropp
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultGroupName=WB Dropp
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\WB Dropp.exe
SetupIconFile=..\src\WBDropp\WBDropp.ico
OutputDir=..\dist
OutputBaseFilename=WBDropp-v{#AppVersion}-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
[Icons]
Name: "{group}\WB Dropp"; Filename: "{app}\WB Dropp.exe"
[Run]
Filename: "{app}\WB Dropp.exe"; Description: "Запустить WB Dropp"; Flags: nowait postinstall skipifsilent
