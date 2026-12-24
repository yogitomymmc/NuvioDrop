#ifndef PayloadDir
  #error "Specify /DPayloadDir with the published application folder."
#endif
#ifndef InstallerOutput
  #define InstallerOutput "."
#endif
#ifndef AppVersion
  #define AppVersion "0.9.3"
#endif
#ifdef InstallerTest
  #define ProductName "NuvioDrop Installer Test"
  #define SetupName "NuvioDrop-Setup-Test"
  #define StartupEntry "NuvioDrop.InstallerTest"
#else
  #define ProductName "NuvioDrop"
  #define SetupName "NuvioDrop-Setup-" + AppVersion + "-x64"
  #define StartupEntry "NuvioDrop"
#endif

[Setup]
#ifdef InstallerTest
AppId={{66D42BCC-F763-45E3-A597-116EF0543815}
#else
AppId={{E07D6470-F76E-41C6-A34B-8BA438C754F1}
AppMutex=Local\NuvioDrop.Windows.Tray
#endif
AppName={#ProductName}
AppVersion={#AppVersion}
AppPublisher=NuvioDrop
AppPublisherURL=https://github.com/yogitomymmc/NuvioDrop
AppSupportURL=https://github.com/yogitomymmc/NuvioDrop/issues
DefaultDirName={localappdata}\Programs\{#ProductName}
DefaultGroupName={#ProductName}
DisableProgramGroupPage=yes
DisableDirPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#InstallerOutput}
OutputBaseFilename={#SetupName}
SetupIconFile={#PayloadDir}\Assets\NuvioDrop.ico
UninstallDisplayIcon={app}\NuvioDrop.exe
WizardStyle=modern
WizardResizable=yes
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=no
RestartApplications=no
SetupLogging=yes
Uninstallable=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes
VersionInfoVersion={#AppVersion}.0

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.DesktopIcon=Создать значок на рабочем столе
english.DesktopIcon=Create a desktop shortcut
russian.LaunchApp=Открыть NuvioDrop
english.LaunchApp=Open NuvioDrop
russian.UninstallApp=Удалить NuvioDrop
english.UninstallApp=Uninstall NuvioDrop

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.log,*-test-result.txt"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#ProductName}"; Filename: "{app}\NuvioDrop.exe"; Parameters: "--show"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallApp}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#ProductName}"; Filename: "{app}\NuvioDrop.exe"; Parameters: "--show"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\NuvioDrop.exe"; Parameters: "--show"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[Code]
var
  LastBootstrapProgress: Integer;
  BootstrapCancelSent: Boolean;

function SetLayeredWindowAttributes(Wnd: HWND; Key: Cardinal; Alpha: Byte;
  Flags: Cardinal): Boolean;
  external 'SetLayeredWindowAttributes@user32.dll stdcall';
function BootstrapGetWindowLong(Wnd: HWND; Index: Integer): Longint;
  external 'GetWindowLongW@user32.dll stdcall';
function BootstrapSetWindowLong(Wnd: HWND; Index: Integer; Value: Longint): Longint;
  external 'SetWindowLongW@user32.dll stdcall';
function BootstrapShowWindow(Wnd: HWND; Command: Integer): Boolean;
  external 'ShowWindow@user32.dll stdcall';

procedure WriteBootstrapProgress(Percent: Integer);
var
  ProgressFile: String;
begin
  if Percent = LastBootstrapProgress then
    exit;
  LastBootstrapProgress := Percent;
  ProgressFile := ExpandConstant('{param:NUVIOPROGRESS|}');
  if ProgressFile <> '' then
    SaveStringToFile(ProgressFile, IntToStr(Percent), False);
end;

procedure InitializeWizard;
begin
  LastBootstrapProgress := -1;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  Percent: Integer;
  CancelFile: String;
begin
  if MaxProgress > 0 then begin
    Percent := Round(CurProgress * 99.0 / MaxProgress);
    WriteBootstrapProgress(Percent);
  end;
  CancelFile := ExpandConstant('{param:NUVIOCANCEL|}');
  if (CancelFile <> '') and FileExists(CancelFile) and not BootstrapCancelSent then begin
    BootstrapCancelSent := True;
    { Inno accepts Close only while the wizard is visible. Make the native
      wizard transparent and nonactivating for this synchronous cancellation,
      then let Inno perform its normal transactional rollback. }
    WizardForm.Left := -32000;
    WizardForm.Top := -32000;
    BootstrapSetWindowLong(WizardForm.Handle, -20,
      BootstrapGetWindowLong(WizardForm.Handle, -20) or $08080080);
    SetLayeredWindowAttributes(WizardForm.Handle, 0, 0, 2);
    WizardForm.CancelButton.Visible := True;
    WizardForm.Show;
    BootstrapShowWindow(WizardForm.Handle, 4);
    WizardForm.Close;
    WizardForm.Hide;
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
var
  CancelFile: String;
begin
  CancelFile := ExpandConstant('{param:NUVIOCANCEL|}');
  if (CancelFile <> '') and FileExists(CancelFile) then
    Confirm := False;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Entry: String;
begin
  if CurStep = ssInstall then
    WriteBootstrapProgress(0);
  if CurStep <> ssPostInstall then
    exit;
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#StartupEntry}', Entry) then
    if Entry <> '' then
      RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#StartupEntry}', '"' + ExpandConstant('{app}\NuvioDrop.exe') + '"');
  WriteBootstrapProgress(100);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Entry, Executable, Quoted: String;
begin
  if CurUninstallStep <> usPostUninstall then
    exit;
  Executable := ExpandConstant('{app}\NuvioDrop.exe');
  Quoted := '"' + Executable + '"';
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#StartupEntry}', Entry) then
    if (CompareText(Entry, Executable) = 0) or
       (CompareText(Copy(Entry, 1, Length(Quoted)), Quoted) = 0) then
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#StartupEntry}');
end;
