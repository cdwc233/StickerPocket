; 表情口袋 Inno Setup 安装脚本
; 构建步骤：
;   1. dotnet publish StickerPocket.App\StickerPocket.App.csproj -c Release -r win-x64 --self-contained true -o dist\StickerPocket
;   2. ISCC installer\StickerPocket.iss
; 产物：dist\StickerPocketSetup-<版本>.exe
; 说明：StickerPocket 仅作项目名保留在仓库、exe 名与发布产物上，面向用户的界面一律用「表情口袋」。

#define MyAppDisplayName "表情口袋"
#define MyAppVersion "1.2.3"
#define MyAppExeName "StickerPocket.App.exe"

[Setup]
; 稳定的 AppId，用于升级/卸载时识别同一应用
AppId={{6B54E7B1-6DB7-4CDA-8B4E-4D1A5B36CD9E}
AppName={#MyAppDisplayName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppDisplayName} {#MyAppVersion}
AppPublisher={#MyAppDisplayName}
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

[InstallDelete]
; 旧版快捷方式名为「表情口袋 · StickerPocket」，升级后清掉，避免开始菜单/桌面出现两个入口
Type: filesandordirs; Name: "{autoprograms}\表情口袋 · StickerPocket"
Type: files; Name: "{autodesktop}\表情口袋 · StickerPocket.lnk"

[Icons]
Name: "{group}\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppDisplayName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
Name: "{userappdata}\Microsoft\Internet Explorer\Quick Launch\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: quicklaunchicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppDisplayName}}"; Flags: nowait postinstall skipifsilent
