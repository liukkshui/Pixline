; ============================================================================
; 轻幕 Pixline v1.3.0 安装程序（Inno Setup 6）
;

#define MyAppName "轻幕 Pixline"
#define MyAppNameEn "Pixline"
#define MyAppVersion "1.3.0"
#define MyAppPublisher "Pixline"
#define MyAppExeName "Pixline.exe"

[Setup]
SetupIconFile=..\src\Sillshot\Assets\Sillshot.ico
AppId={{8E7B4C2A-5D31-4F6E-9A88-2C1D77E4B903}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppNameEn}
DefaultGroupName={#MyAppName}
UninstallDisplayName={#MyAppName} v{#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir=installer
OutputBaseFilename=Pixline-Setup-v{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; 安装/卸载前先结束运行中的实例，避免文件占用
CloseApplications=yes
RestartApplications=no
; 中文界面
ShowLanguageDialog=no
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
; 简体中文是非官方语言包，随仓库走（scripts\languages），不依赖安装机 Inno 目录
Name: "chinese"; MessagesFile: "languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{app}\Sillshot.exe"
Type: files; Name: "{app}\Sillshot.pdb"

[Files]
Source: "..\build\installer\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStep(UninstallStep: TUninstallStep);
var
  LocalDataDir: string;
  RoamingDataDir: string;
begin
  if UninstallStep = usPostUninstall then
  begin
    LocalDataDir := ExpandConstant('{localappdata}\Pixline');
    RoamingDataDir := ExpandConstant('{appdata}\Pixline');
    if DirExists(LocalDataDir) or DirExists(RoamingDataDir) then
    begin
      if MsgBox('是否同时删除用户数据（设置、日志与缓存）？' #13#10
                + '选择「是」将彻底清除；选择「否」保留数据供下次安装使用。',
                mbConfirmation, MB_YESNO) = IDYES then
      begin
        if DirExists(LocalDataDir) then DelTree(LocalDataDir, True, True, True);
        if DirExists(RoamingDataDir) then DelTree(RoamingDataDir, True, True, True);
      end;
    end;
  end;
end;
