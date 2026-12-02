; ============================================================================
; Sillshot 窗拍 v1.2.2 安装程序（Inno Setup 6）
;
; 功能：
;   - 安装：主程序 + 离线 OCR 语言包（tessdata）+ 可选离线翻译模型（约 220MB）
;   - 卸载：控制面板「应用」条目 + unins000.exe 卸载向导（Inno 内建），
;           卸载时可勾选保留用户数据（设置/历史/翻译模型）
; ============================================================================

#define MyAppName "Sillshot 窗拍"
#define MyAppNameEn "Sillshot"
#define MyAppVersion "1.2.2"
#define MyAppPublisher "Sillshot"
#define MyAppExeName "Sillshot.exe"

[Setup]
AppId={{8E7B4C2A-5D31-4F6E-9A88-2C1D77E4B903}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppNameEn}
DefaultGroupName={#MyAppName}
UninstallDisplayName={#MyAppName} v{#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir=installer
OutputBaseFilename=Sillshot-Setup-v{#MyAppVersion}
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
Name: "translationmodels"; Description: "同时安装离线翻译模型（约 220 MB，离线翻译必需）"; GroupDescription: "离线能力"; Flags: checkedonce

[Files]
; 主程序（自包含单文件 + WPF 原生库 + ONNX Runtime）
; SourceBase = build\installer（ISCC 用 /D 传不进来，直接用相对脚本目录的上一层）
Source: "..\build\installer\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 离线 OCR 语言包（必装，共 6.3MB）
Source: "..\build\installer\tessdata\*.traineddata"; DestDir: "{app}\tessdata"; Flags: ignoreversion
; 离线翻译模型（可选任务，安装后由 [Code] 复制到 %LocalAppData%\Sillshot\models）
Source: "..\build\installer\translation-models\*"; DestDir: "{app}\translation-models"; Flags: ignoreversion recursesubdirs createallsubdirs; Tasks: translationmodels

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 卸载清掉安装目录内的运行期产物；%LocalAppData% 用户数据由卸载向导询问后处理
Type: filesandordirs; Name: "{app}\tessdata"
Type: filesandordirs; Name: "{app}\translation-models"

[Code]
// ---------- 卸载向导：询问是否保留用户数据 ----------
// 用户数据：%LocalAppData%\Sillshot\（settings.json / history / edited / models / cache）
// 默认保留（换机升级场景），明确选择「不保留」才整目录删除。
//
// 实现说明：Inno 的事件钩子是"最后一次定义生效"，且不允许两个同名过程。
// 卸载询问与安装后复制模型统一收敛到一个 CurUninstallStep / CurStepChanged 里。

var
  resultCode_unused: Integer;

procedure CurUninstallStep(UninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if UninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\Sillshot');
    if DirExists(DataDir) then
    begin
      if MsgBox('是否同时删除用户数据（设置、历史记录、离线翻译模型）？' #13#10
                + '选择「是」将彻底清除；选择「否」保留数据供下次安装使用。',
                mbConfirmation, MB_YESNO) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;

// ---------- 安装前结束运行中的 Sillshot ----------

function InitializeSetup(): Boolean;
var
  resultCode: Integer;
begin
  Exec(ExpandConstant('{cmd}'), '/C taskkill /f /im Sillshot.exe',
       '', SW_HIDE, ewWaitUntilTerminated, resultCode);
  Result := True;
end;

// ---------- 安装完成：把随包翻译模型落到 %LocalAppData% ----------

procedure CurStepChanged(Step: TSetupStep);
var
  ModelSrc, ModelDst: string;
begin
  if Step = ssPostInstall then
  begin
    if IsTaskSelected('translationmodels') then
    begin
      ModelSrc := ExpandConstant('{app}\translation-models');
      ModelDst := ExpandConstant('{localappdata}\Sillshot\models');
      if DirExists(ModelSrc) then
      begin
        ForceDirectories(ModelDst);
        // 目录复制：Inno 没有内建目录复制，用 xcopy
        Exec(ExpandConstant('{cmd}'),
             '/C xcopy "' + ModelSrc + '" "' + ModelDst + '" /E /I /Y /Q',
             '', SW_HIDE, ewWaitUntilTerminated, resultCode_unused);
      end;
    end;
  end;
end;
