; Windows Customizer — Zero-Admin Per-User Installer (Inno Setup 6)
; Installs cleanly into %LOCALAPPDATA%\Programs\WindowsCustomizer with full Start Menu,
; Desktop shortcut, Windows Apps & Features Uninstall entry, and automatic restoration
; of every customized folder/system icon/shortcut/menu when uninstalled.

#ifndef MyAppVersion
  #define MyAppVersion "0.6.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\WindowsCustomizer"
#endif

#ifndef OutputDir
  #define OutputDir "..\releases"
#endif

#define MyAppName "Windows Customizer"
#define MyAppPublisher "delyukinoleksandr-arch"
#define MyAppURL "https://github.com/delyukinoleksandr-arch/wincustomizer"
#define MyAppExeName "WindowsCustomizer.exe"

[Setup]
AppId={{8D6E7B92-3F2A-4D1B-9C4E-7A1B2C3D4E5F}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\WindowsCustomizer
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Zero Administrator UAC prompt required!
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=WindowsCustomizer-v{#MyAppVersion}-Setup
SetupIconFile=..\src\WindowsCustomizer.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "ukrainian"; MessagesFile: "compiler:Languages\Ukrainian.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "polish"; MessagesFile: "compiler:Languages\Polish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\AppIcon.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\AppIcon.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Cleanly restore all customized folders, system icons (incl. Recycle Bin Default),
; app shortcuts, Desktop font, Explorer context menu, and Startup entry BEFORE deleting files!
Filename: "{app}\{#MyAppExeName}"; Parameters: "--uninstall-cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "CleanupIconsAndShell"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  { Automatically close any background tray instance so users never see "already running" errors }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM WindowsCustomizer.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(350);
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\WindowsCustomizer');
    if DirExists(DataDir) then
    begin
      if MsgBox('Remove saved Windows Customizer settings and backup data?' + #13#10 + DataDir,
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
