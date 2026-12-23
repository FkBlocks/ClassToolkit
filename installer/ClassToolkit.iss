#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#define MyAppName "ClassToolkit"
#define MyAppPublisher "FkBlocks"
#define MyAppURL "https://github.com/FkBlocks/ClassToolkit"
#define MyAppExeName "ClassToolkit.exe"

[Setup]
; 固定不变的 AppId，后续升级必须保持一致
AppId={{8E4B2C1A-7F6D-4A9B-9C3E-2D5F6A7B8C9D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}

; 按用户安装，避免 UAC 和 Program Files 写权限问题
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousAppDir=yes

; Inno Setup 6.3 及以上使用 x64compatible；旧版本可改成 x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

OutputDir=..\dist
OutputBaseFilename=ClassToolkit-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

CloseApplications=yes
RestartApplications=no
AppMutex=Local\ClassToolkit.SingleInstance
SetupLogging=yes

; 项目根目录有 GPLv3 LICENSE，可选择显示许可页
LicenseFile=..\LICENSE

; 如果有图标，取消下面注释
; SetupIconFile=..\assets\ClassToolkit.ico

UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
; 默认英文语言文件
Name: "english"; MessagesFile: "compiler:Default.isl"
; 如果需要中文安装界面，把 ChineseSimplified.isl 放进 installer\Languages，
; 然后取消下面这行注释
; Name: "chinesesimplified"; MessagesFile: "installer\Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; 只清理安装器拥有的内置工具目录，绝对不要清理整个 Tools 目录
Type: filesandordirs; Name: "{app}\Tools\ClassToolkit.RandomName"
Type: filesandordirs; Name: "{app}\Tools\ClassToolkit.CountDown"
Type: filesandordirs; Name: "{app}\Tools\ClassToolkit.VolumeControl"
Type: filesandordirs; Name: "{app}\Tools\ClassToolkit.PPTService"
Type: filesandordirs; Name: "{app}\Tools\ClassToolkit.Settings"

; 清理根目录旧程序文件，防止旧版本 DLL 残留。
; 不清理 data/、old_version/、用户市场工具。
Type: files; Name: "{app}\ClassToolkit.exe"
Type: files; Name: "{app}\updater.exe"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.pdb"
Type: files; Name: "{app}\*.deps.json"
Type: files; Name: "{app}\*.runtimeconfig.json"

[Files]
; 根目录程序文件。不写 recursesubdirs，避免把 publish\data 带进去
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion

; 五个内置工具，只复制安装器管理的目录
Source: "..\publish\Tools\ClassToolkit.RandomName\*"; DestDir: "{app}\Tools\ClassToolkit.RandomName"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\publish\Tools\ClassToolkit.CountDown\*"; DestDir: "{app}\Tools\ClassToolkit.CountDown"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\publish\Tools\ClassToolkit.VolumeControl\*"; DestDir: "{app}\Tools\ClassToolkit.VolumeControl"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\publish\Tools\ClassToolkit.PPTService\*"; DestDir: "{app}\Tools\ClassToolkit.PPTService"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\publish\Tools\ClassToolkit.Settings\*"; DestDir: "{app}\Tools\ClassToolkit.Settings"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure KillKnownProcesses;
var
  ResultCode: Integer;
begin
  // 正常更新流程中，主程序、Settings、updater 应该已经自行退出。
  // 这里只是用户手动运行 Setup、或某个工具没退出时的兜底。
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ClassToolkit.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ClassToolkit.Settings.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ClassToolkit.RandomName.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ClassToolkit.CountDown.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ClassToolkit.VolumeControl.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ClassToolkit.PPTService.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM updater.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillKnownProcesses;
  Result := '';
end;
