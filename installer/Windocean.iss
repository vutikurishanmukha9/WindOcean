#ifndef PayloadDirectory
  #define PayloadDirectory AddBackslash(SourcePath) + "..\artifacts\native-win-x64"
#endif
#ifndef ReleaseVersion
  #define ReleaseVersion GetFileVersionString(AddBackslash(PayloadDirectory) + "Windocean.exe")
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
MinVersion=10.0.22000
CloseApplications=yes
AppMutex=WindoceanClean.Running
#ifdef ReleaseSigning
SignTool=WindoceanRelease
#endif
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

[Code]
function InitializeSetup(): Boolean;
begin
  Result := not (RegValueExists(HKCU64, 'Software\Windocean\Installer', 'Installed') or
    RegValueExists(HKLM64, 'Software\Windocean\Installer', 'Installed'));
  if not Result then
    SuppressibleMsgBox('Uninstall the WindOcean Clean MSI before installing this edition.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  IndexDirectory, IndexPath, LockPath: String;
  Removed: Boolean;
begin
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then Exit;
  IndexDirectory := ExpandConstant('{localappdata}\Windocean Clean');
  IndexPath := AddBackslash(IndexDirectory) + 'storage.sqlite';
  LockPath := AddBackslash(IndexDirectory) + 'agent.lock';
  if not (FileExists(IndexPath) or FileExists(IndexPath + '-wal') or FileExists(IndexPath + '-shm') or
      FileExists(IndexPath + '-journal') or FileExists(LockPath)) then Exit;
  if MsgBox('Remove the local storage index and scan history?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Exit;
  Removed := True;
  if FileExists(IndexPath) and not DeleteFile(IndexPath) then Removed := False;
  if Removed then begin
    if FileExists(IndexPath + '-wal') and not DeleteFile(IndexPath + '-wal') then Removed := False;
    if FileExists(IndexPath + '-shm') and not DeleteFile(IndexPath + '-shm') then Removed := False;
    if FileExists(IndexPath + '-journal') and not DeleteFile(IndexPath + '-journal') then Removed := False;
    if FileExists(LockPath) and not DeleteFile(LockPath) then Removed := False;
  end;
  if Removed then RemoveDir(IndexDirectory)
  else MsgBox('Some local index files could not be removed from ' + IndexDirectory + '.', mbError, MB_OK);
end;
