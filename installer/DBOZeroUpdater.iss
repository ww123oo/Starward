; =====================================================================
; DBOZeroUpdater.iss - Inno Setup script for DBOZero Updater
; (Starward-DBOZero fork, unpackaged WinUI 3, self-contained win-x64)
;
; Build via build-installer.bat, or manually:
;   ISCC /DMyAppVersion=1.7.0 /DSourceDir=<publish folder> ^
;        /DOutputDir=<output folder> DBOZeroUpdater.iss
; Requires Inno Setup 6.3 or newer (x64compatible architecture value).
; This file is UTF-8 with BOM so the Traditional Chinese strings below
; compile correctly; keep the BOM if you edit it.
;
; Design notes:
; - Per-user install (PrivilegesRequired=lowest) into
;   %LOCALAPPDATA%\Programs\DBOZeroUpdater: no UAC prompt, and the
;   in-app self-update can replace files in place. Do NOT move this
;   to Program Files or zip self-update will stop working.
; - User data lives OUTSIDE the install folder and is never touched:
;     %LOCALAPPDATA%\DBOZeroLauncher\  (settings.json, updates\)
;     %LOCALAPPDATA%\Starward\         (AppConfig / database)
;   Uninstall removes program files and shortcuts only; data stays.
;   A portable data\ folder next to the exe is also preserved
;   (excluded from [Files] overwrite and from uninstall deletion).
; - Auto-start (HKCU Run) and dbozero:// protocol registration are
;   managed by the app itself (DboShellService); the installer does
;   not write them, so the in-app toggles stay the single source.
; - Unsigned installer: Windows SmartScreen will warn on first run
;   until a code-signing certificate is added (see [Setup] SignTool
;   comment). MSIX was rejected: it needs a trusted certificate and
;   package identity, which fights the in-place self-update design.
; =====================================================================

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif
; Numeric x.x.x.x for the exe version resource (MyAppVersion may carry
; a -preview suffix, which VersionInfoVersion does not accept).
; build-installer.bat passes this explicitly.
#ifndef MyVersionInfoVersion
  #define MyVersionInfoVersion MyAppVersion
#endif

#define MyAppName "DBOZero 更新器"
#define MyAppExeName "Starward.exe"
#define MyAppPublisher "DBOZero Updater"
#define MyAppURL "https://github.com/ww123oo/DBOZero-Updater"

[Setup]
; AppId is the upgrade identity: NEVER change it after first release,
; or upgrades/uninstall will treat the app as a different product.
AppId={{8B26B2F1-18B0-4F81-987D-2FB170AFD506}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
VersionInfoVersion={#MyVersionInfoVersion}
DefaultDirName={localappdata}\Programs\DBOZeroUpdater
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=DBOZeroUpdater-Setup-{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; Close a running instance during upgrade (Restart Manager). The
; self-update helper bat also waits for the old PID and passes
; /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS for silent installs.
CloseApplications=yes
RestartApplications=no
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
; Uncomment after configuring a signing tool in Inno Setup
; (Tools > Configure Sign Tools) to remove SmartScreen warnings:
; SignTool=mysigntool
; SignedUninstaller=yes

[Languages]
; Traditional Chinese UI. ChineseTraditional.isl ships with recent
; Inno Setup 6 releases; if ISCC cannot find it, download the
; translation from https://jrsoftware.org/files/istrans/ into
; <Inno Setup>\Languages\, or switch the line below to English.isl
; (the app itself stays Traditional Chinese either way).
Name: "chinesetraditional"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"
; Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesetraditional.CreateDesktopIcon=建立桌面捷徑
chinesetraditional.LaunchAfterInstall=立即啟動 DBOZero 更新器
chinesetraditional.UninstallShortcut=解除安裝 DBOZero 更新器

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; Whole self-contained publish folder. data\* is portable user data:
; never overwrite it on upgrade (and it is not installed fresh).
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "data\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon
Name: "{autoprograms}\{cm:UninstallShortcut}"; Filename: "{uninstallexe}"

[Run]
; Interactive install: offer to launch at the end (unchecked in silent).
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Only files the app may drop inside the install folder itself.
; User data under %LOCALAPPDATA% and a portable data\ folder are
; intentionally preserved (delete them manually for a clean wipe).
Type: files; Name: "{app}\*.log"

[Code]
// Silent install = in-app self-update: [Run] is skipped when silent,
// so relaunch the app here once files are in place. Interactive
// installs use the [Run] checkbox instead (no double launch).
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if (CurStep = ssPostInstall) and WizardSilent then
  begin
    Exec(ExpandConstant('{app}\{#MyAppExeName}'), '', ExpandConstant('{app}'),
      SW_SHOWNORMAL, ewNoWait, ResultCode);
  end;
end;
