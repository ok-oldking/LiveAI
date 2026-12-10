; LiveAI installer. Built by tools\build-release.ps1, which passes:
;   /DAppVersion=1.2.3 /DAppNumericVersion=1.2.3 /DSourceDir=<publish dir> /DOutputDir=<dist> /DOutputBaseName=<name>
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion AppVersion
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef OutputBaseName
  #define OutputBaseName "LiveAI-v" + AppVersion + "-setup"
#endif

#define AppName "LiveAI"
#define AppExe "LiveAI.exe"

[Setup]
; Fixed id: upgrades and the uninstall entry stay the same across versions.
AppId={{B7F3A6D2-5C84-4E3B-9F21-6D0E4A8C1B55}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=ok-oldking
AppPublisherURL=https://github.com/ok-oldking/LiveAI
AppSupportURL=https://github.com/ok-oldking/LiveAI/issues
AppUpdatesURL=https://github.com/ok-oldking/LiveAI/releases
VersionInfoVersion={#AppNumericVersion}
; LiveAI keeps its settings, logs and browser profile in %APPDATA%\LiveAI, so a per-user install needs
; no administrator rights and the in-app updater can replace the program files itself.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\LiveAI
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseName}
SetupIconFile=..\src\LiveAI.App\Assets\liveai.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

; The Simplified Chinese wizard text is not in every Inno Setup install, so take it from wherever it
; is and fall back to English.
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
  #define ChineseSimplifiedIsl "compiler:Languages\ChineseSimplified.isl"
#elif FileExists(AddBackslash(CompilerPath) + "Languages\Unofficial\ChineseSimplified.isl")
  #define ChineseSimplifiedIsl "compiler:Languages\Unofficial\ChineseSimplified.isl"
#elif FileExists(AddBackslash(SourcePath) + "ChineseSimplified.isl")
  #define ChineseSimplifiedIsl AddBackslash(SourcePath) + "ChineseSimplified.isl"
#endif

[Languages]
#ifdef ChineseSimplifiedIsl
Name: "chinesesimplified"; MessagesFile: "{#ChineseSimplifiedIsl}"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallDelete]
; What an in-app update left behind. Settings and logs in %APPDATA%\LiveAI are kept.
Type: files; Name: "{app}\*.old"
Type: files; Name: "{app}\update-cleanup.txt"
