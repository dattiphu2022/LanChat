#ifndef AppVersion
  #define AppVersion "2.0.0"
#endif
#ifndef PublishDir
  #if FileExists("PublishDir.local.iss")
    #include "PublishDir.local.iss"
  #else
    #error Publish LanChat.WinForms once to generate the installer input path.
  #endif
#endif
#if !FileExists(AddBackslash(PublishDir) + "LICENSE.txt") || !FileExists(AddBackslash(PublishDir) + "THIRD-PARTY-NOTICES.txt")
  #error The publish directory must include LICENSE.txt and THIRD-PARTY-NOTICES.txt. Publish LanChat again before compiling.
#endif
#define AppExe "LanChat.WinForms.exe"
#ifndef SetupOutputName
  #define SetupOutputName "LanChat-Setup-Windows-x64-" + AppVersion
#endif
#ifndef SetupOutputDirectory
  #define SetupOutputDirectory "..\artifacts\installer"
#endif

[Setup]
AppId={{4E443C61-CA96-4788-A06E-3505499B0317}
AppName=LanChat
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductVersion={#AppVersion}
AppPublisher=LanChat
DefaultDirName={localappdata}\Programs\LanChat
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.18362
AppMutex=Global\LanChat.WinForms.3D1D7FFD9E1C47B499752218E7C71FF3
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
OutputDir={#SetupOutputDirectory}
OutputBaseFilename={#SetupOutputName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\LanChat.WinForms\Assets\LanChat.ico
#ifdef LanChatDevelopmentSigning
SignTool=LanChatDevelopment
SignedUninstaller=yes
#endif

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,default-network.json,DefaultNetwork.local.json"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Icons]
Name: "{userprograms}\LanChat"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\LanChat"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Description: "Open LanChat"; Flags: nowait postinstall skipifsilent
