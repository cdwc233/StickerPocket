; 表情口袋（StickerPocket）Inno Setup 安装脚本
; 构建步骤：
;   1. dotnet publish StickerPocket.App\StickerPocket.App.csproj -c Release -r win-x64 --self-contained true -o dist\StickerPocket
;   2. ISCC installer\StickerPocket.iss
; 产物：dist\StickerPocketSetup-<版本>.exe

#define MyAppDisplayName "表情口袋 · StickerPocket"
#define MyAppVersion "1.0.0"
#define MyAppExeName "StickerPocket.App.exe"

[Setup]
; 稳定的 AppId，用于升级/卸载时识别同一应用
AppId={{6B54E7B1-6DB7-4CDA-8B4E-4D1A5B36CD9E}
AppName={#MyAppDisplayName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppDisplayName} {#MyAppVersion}
AppPublisher=StickerPocket
DefaultDirName={autopf}\StickerPocket
DefaultGroupName={#MyAppDisplayName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
UsePreviousAppDir=yes
OutputDir=..\dist
OutputBaseFilename=StickerPocketSetup-{#MyAppVersion}
SetupIconFile=..\StickerPocket.App\Assets\app.ico
UninstallDisplayName={#MyAppDisplayName}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "quicklaunchicon"; Description: "{cm:CreateQuickLaunchIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\StickerPocket\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppDisplayName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
Name: "{userappdata}\Microsoft\Internet Explorer\Quick Launch\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: quicklaunchicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppDisplayName}}"; Flags: nowait postinstall skipifsilent
