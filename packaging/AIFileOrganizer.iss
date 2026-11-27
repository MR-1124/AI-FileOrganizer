; Optional Inno Setup 6 recipe for future CI packaging if Inno Setup is available.
; Phase 8 local release uses packaging\Build-Release.ps1 + Install-AIFileOrganizer.ps1 directly
; (Inno Setup was not installed in the build environment).

#define MyAppName "AI File Organizer"
#define MyAppVersion "0.9.0-rc.3"
#define MyAppPublisher "AI File Organizer"
#define MyAppExeName "AIFileOrganizer.App.exe"
#define PayloadDir "..\artifacts\release\AIFileOrganizer-0.9.0-rc.3-win-x64-installer\payload"

[Setup]
AppId={{8D6B4F43-2C7E-4B18-8E5D-6F8A1F5D8C10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\AIFileOrganizer
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts\release
OutputBaseFilename=AIFileOrganizer-{#MyAppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
