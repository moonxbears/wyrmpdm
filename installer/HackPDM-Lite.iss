; HackPDM Lite Windows installer (Inno Setup 6.3+), built by .github/workflows/windows-release.yml:
;   iscc /DAppVersion=1.2.0 /DSourceDir=..\publish\HackPDM-Lite /DOutputDir=..\artifacts installer\HackPDM-Lite.iss
; Installs for the current user only (no administrator rights), so the in-app updater can run it.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\HackPDM-Lite"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

[Setup]
; keep this id: it is how an update finds the installed copy (distinct from any other HackPDM edition)
AppId={{C8F2E4A1-7B3D-4E91-9A5C-6D0F1B8E2A37}}
AppName=HackPDM Lite
AppVersion={#AppVersion}
AppVerName=HackPDM Lite {#AppVersion}
AppPublisher=HackPDM
AppPublisherURL=https://github.com/moonxbears/wyrmpdm
AppSupportURL=https://github.com/moonxbears/wyrmpdm/issues
AppUpdatesURL=https://github.com/moonxbears/wyrmpdm/releases
DefaultDirName={localappdata}\Programs\HackPDM-Lite
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=HackPDM-Lite-{#AppVersion}-win-x64-setup
SetupIconFile=..\Src\HackPDM.Lite\Assets\hackpdm-icon.ico
LicenseFile=..\LICENSE
VersionInfoProductName=HackPDM Lite
VersionInfoCompany=HackPDM
VersionInfoDescription=HackPDM Lite Setup — Open-source PDM client for CAD & Odoo
VersionInfoVersion={#AppVersion}.0
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; an update closes the running app first (the updater exits it as well)
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\HackPDM.Lite.exe
UninstallDisplayName=HackPDM Lite

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\HackPDM Lite"; Filename: "{app}\HackPDM.Lite.exe"
Name: "{autodesktop}\HackPDM Lite"; Filename: "{app}\HackPDM.Lite.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\HackPDM.Lite.exe"; Description: "Start HackPDM Lite"; Flags: nowait postinstall skipifsilent
