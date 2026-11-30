#ifndef ReleaseVersion
  #define ReleaseVersion "0.1.0"
#endif
#ifndef PayloadDirectory
  #define PayloadDirectory "..\artifacts\win-x64"
#endif

[Setup]
AppId={{B095DDC0-F4C3-4B34-9F03-C472BCFD242F}
AppName=Windocean Clean
AppVersion={#ReleaseVersion}
DefaultDirName={localappdata}\Programs\Windocean Clean
DefaultGroupName=Windocean Clean
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\artifacts
OutputBaseFilename=WindoceanClean-Setup
Compression=lzma2
WizardStyle=modern

[Files]
Source: "{#PayloadDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Windocean Clean"; Filename: "{app}\Windocean.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\Windocean.exe"; Description: "Open Windocean Clean"; Flags: nowait postinstall skipifsilent
