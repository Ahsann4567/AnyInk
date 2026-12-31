; AnyInk installer (Inno Setup 6)
;
; Per-user install (no admin) into {localappdata}\Programs\AnyInk,
; so the in-app exe-replace auto-update keeps working without elevation.
;
; Build (from the repo root, after publishing the portable exe to publish\):
;   ISCC.exe /DSourceExe=publish\AnyInk.exe installer\AnyInk.iss
; SourceExe is resolved relative to this script's folder when relative;
; the default below expects ..\publish\AnyInk.exe (repo-root publish\).
; Output: installer\Output\AnyInk-Setup.exe

#ifndef SourceExe
  #define SourceExe "..\publish\AnyInk.exe"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.17"
#endif
; Arch=x86 builds the 32-bit installer (AnyInk-Setup-x86.exe);
; default keeps the existing 64-bit installer exactly as before.
; Combined=1 builds ONE installer carrying both builds (like
; Note 3): it detects the PC architecture and installs the
; matching exe. Requires SourceExeX64 + SourceExeX86 defines.
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef Combined
  #define Combined 0
#endif
#ifndef SourceExeX64
  #define SourceExeX64 "..\publish\AnyInk.exe"
#endif
#ifndef SourceExeX86
  #define SourceExeX86 "..\publish-x86\AnyInk.exe"
#endif
; MultiFile=1: installed layout like Note — one combined
; installer, inside everything separate (small AnyInk.exe
; launcher, AnyInk.dll, runtime/module/native DLLs incl.
; the lazy AnyInk.Resource.Uhd.dll UHD pack, which the
; recursesubdirs publish-folder copy below carries with no
; extra entry; portable single-file bundles it inside),
; Resources folder). Requires SourceDirX64 + SourceDirX86
; (multi-file publish folders). Portable single-file stays a
; separate optional asset; in-app update still swaps in that
; single-file exe, which runs standalone over this layout.
#ifndef MultiFile
  #define MultiFile 0
#endif
#ifndef SourceDirX64
  #define SourceDirX64 "..\publish-installed-x64"
#endif
#ifndef SourceDirX86
  #define SourceDirX86 "..\publish-installed-x86"
#endif

#define AppName "AnyInk"
#define AppPublisher "AhsAn (Ahsanul Haque)"
#define AppExeName "AnyInk.exe"
#define AppUrl "https://github.com/Ahsann4567/AnyInk"

[Setup]
; Stable AppId: keep this GUID forever so upgrades/uninstall match.
AppId={{8F3A2C41-6B7D-4E9A-9C15-2D5E7A1B4F60}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Setup
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}.0

; Per-user: no admin prompt, installs under the user's LocalAppData.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes

LicenseFile=..\LICENSE
SetupIconFile=..\Assets\AnyInk.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=Output
#if Combined
OutputBaseFilename=AnyInk-Setup
ArchitecturesAllowed=x86compatible
ArchitecturesInstallIn64BitMode=x64compatible
#elif Arch == "x86"
OutputBaseFilename=AnyInk-Setup-x86
ArchitecturesAllowed=x86compatible
#else
OutputBaseFilename=AnyInk-Setup
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0

; Updating over a running copy: ask Windows Restart Manager to close the
; app gracefully (it autosaves), then offer to relaunch after install.
CloseApplications=yes
CloseApplicationsFilter={#AppExeName},AhsAnnotate.exe
RestartApplications=yes
AllowCancelDuringInstall=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: checkedonce
Name: "pdfopenwith"; Description: "Add AnyInk to the PDF and .ink project ""Open with"" menus (does not change your default PDF app)"; GroupDescription: "Integration:"; Flags: checkedonce

[InstallDelete]
Type: files; Name: "{app}\pdf-v2.ico"
Type: files; Name: "{app}\pdf.ico"
Type: files; Name: "{app}\project.ico"

[Files]
#if MultiFile
Source: "{#SourceDirX64}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: Is64BitInstallMode
Source: "{#SourceDirX86}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: not Is64BitInstallMode
#elif Combined
Source: "{#SourceExeX64}"; DestDir: "{app}"; DestName: "{#AppExeName}"; Flags: ignoreversion; Check: Is64BitInstallMode
Source: "{#SourceExeX86}"; DestDir: "{app}"; DestName: "{#AppExeName}"; Flags: ignoreversion; Check: not Is64BitInstallMode
#else
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "{#AppExeName}"; Flags: ignoreversion
#endif
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\Assets\pdf-v3.ico"; DestDir: "{app}"; DestName: "pdf-v3.ico"; Flags: ignoreversion
Source: "..\Assets\project-v2.ico"; DestDir: "{app}"; DestName: "project-v2.ico"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExeName}"; Comment: "Your page. Your zoom. Your ink."
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExeName}"; Comment: "Your page. Your zoom. Your ink."; Tasks: desktopicon

[Registry]
; PDF "Open with" registration (per-user, same keys the app itself writes).
; This only adds AnyInk to the Open with list; the default PDF app
; is never changed. Removed on uninstall.
Root: HKCU; Subkey: "Software\Classes\AnyInk.PDF"; ValueType: string; ValueName: ""; ValueData: "PDF document (AnyInk)"; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\AnyInk.PDF\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\pdf-v3.ico"",0"; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\AnyInk.PDF\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: string; ValueName: "AnyInk.PDF"; ValueData: ""; Flags: uninsdeletevalue; Tasks: pdfopenwith
; Default-apps capability: lets Windows list AnyInk in Settings > Default
; apps so the user can choose it for .pdf (then PDF files show our icon).
Root: HKCU; Subkey: "Software\AnyInk\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "AnyInk"; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\AnyInk\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Annotate PDFs your way. Your page. Your zoom. Your ink."; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\AnyInk\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "AnyInk.PDF"; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\AnyInk\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ink"; ValueData: "AnyInk.Project"; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\AnyInk\Capabilities\FileAssociations"; ValueType: string; ValueName: ".AhsAn"; ValueData: "AnyInk.Project"; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\AnyInk\Capabilities\FileAssociations"; ValueType: string; ValueName: ".anyink"; ValueData: "AnyInk.Project"; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\AnyInk\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ahsa"; ValueData: "AnyInk.Project"; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "AnyInk"; ValueData: "Software\AnyInk\Capabilities"; Flags: uninsdeletevalue; Tasks: pdfopenwith
; .ink project "Open with" registration (per-user, same pattern; legacy .AhsAn/.anyink/.ahsa too).
Root: HKCU; Subkey: "Software\Classes\AnyInk.Project"; ValueType: string; ValueName: ""; ValueData: "AnyInk project (editable annotations)"; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\AnyInk.Project\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\project-v2.ico"",0"; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\AnyInk.Project\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""; Flags: uninsdeletekey; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\.ink\OpenWithProgids"; ValueType: string; ValueName: "AnyInk.Project"; ValueData: ""; Flags: uninsdeletevalue; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\.AhsAn\OpenWithProgids"; ValueType: string; ValueName: "AnyInk.Project"; ValueData: ""; Flags: uninsdeletevalue; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\.anyink\OpenWithProgids"; ValueType: string; ValueName: "AnyInk.Project"; ValueData: ""; Flags: uninsdeletevalue; Tasks: pdfopenwith
Root: HKCU; Subkey: "Software\Classes\.ahsa\OpenWithProgids"; ValueType: string; ValueName: "AnyInk.Project"; ValueData: ""; Flags: uninsdeletevalue; Tasks: pdfopenwith

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Leftover update-swap backup, if an update was interrupted.
Type: files; Name: "{app}\{#AppExeName}.old"
