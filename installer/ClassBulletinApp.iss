; 班级公布栏 安装脚本（Inno Setup 7）
; 构建：ISCC.exe ClassBulletinApp.iss
; 前置：先执行 publish，生成 ..\dist\portable 目录

#define MyAppName      "班级公布栏"
#define MyAppVersion   "1.0.61"
#define MyAppPublisher "逆流的鱼"
#define MyAppURL       ""
#define MyAppExeName   "ClassBulletinApp.exe"
#define MySourceDir    "..\dist\portable"

[Setup]
AppId={{A7E3C1D4-5B92-4F86-9C3A-8E1D2B7F4A60}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=教室多媒体屏班级公布栏
; C 盘是系统盘、教室机普遍偏小：默认装 D 盘根目录（数据目录默认 D:\班级公布栏数据）。
; 没有 D 盘的机器在 InitializeWizard 里自动退回原来的 C 盘用户目录。
DefaultDirName=D:\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; 教室机可能把程序放到空间较大的盘（如 D 盘）：每次安装都显示目录页，静默安装仍可用 /DIR=
DisableDirPage=no
LicenseFile=
OutputDir=..\dist
OutputBaseFilename=ClassBulletinApp-{#MyAppVersion}-setup-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
LZMANumBlockThreads=4
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; 按当前用户安装：不需要管理员权限，双击即可装（教室机更省事）
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
SetupIconFile=
UninstallDisplayIcon={app}\{#MyAppExeName}
; 自包含发布（自带 .NET 8 运行时），无需额外依赖
ChangesEnvironment=no
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标:"; Flags: unchecked
Name: "startonlogin"; Description: "开机自动启动"; GroupDescription: "启动选项:"; Flags: unchecked
; v1.7：内置可选模块（默认勾选；取消勾选只是不启用入口，不删除成绩 / 黑板数据，装完也能在「设置模块 → 模块管理」里打开）
Name: "modgrade"; Description: "成绩中心（成绩录入 / 导入 / 统计 / 成长轨迹）"; GroupDescription: "可选模块:"
Name: "modboard"; Description: "黑板（涂鸦板：便签 / 作业 / 手写 / 多板管理）"; GroupDescription: "可选模块:"
Name: "modseat"; Description: "座位表（考勤 / 点评 / 随机抽人 / 座位包下发）"; GroupDescription: "可选模块:"

[Files]
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; 开机自启（写入当前用户 Run 项，与程序内「设置」里的开关一致）
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "ClassBulletinApp"; ValueData: """{app}\{#MyAppExeName}"""; \
    Flags: uninsdeletevalue; Tasks: startonlogin
; 安装时模块选择种子（逗号分隔的启用模块 ID）。程序首次启动写入 settings.json 的 EnabledModules；
; 之后以「设置模块 → 模块管理」里的运行时启停为准，重装 / 升级不会覆盖教师已改的开关。
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "grades,board,seat"; Flags: uninsdeletevalue; Tasks: modgrade and modboard and modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "grades,board"; Flags: uninsdeletevalue; Tasks: modgrade and modboard and not modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "grades,seat"; Flags: uninsdeletevalue; Tasks: modgrade and not modboard and modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "grades"; Flags: uninsdeletevalue; Tasks: modgrade and not modboard and not modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "board,seat"; Flags: uninsdeletevalue; Tasks: not modgrade and modboard and modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "board"; Flags: uninsdeletevalue; Tasks: not modgrade and modboard and not modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: "seat"; Flags: uninsdeletevalue; Tasks: not modgrade and not modboard and modseat
Root: HKCU; Subkey: "Software\ClassBulletinApp"; ValueType: string; ValueName: "InstalledModules"; \
    ValueData: ""; Flags: uninsdeletevalue; Tasks: not modgrade and not modboard and not modseat

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

; ----------------------------------------------------------------------------
; 卸载增强：
;  1) 卸载前强制结束仍在运行的程序（程序常驻托盘，点关闭只隐藏不退出，会占用文件）
;  2) 卸载时弹窗让用户自行选择「彻底无残留 / 保留用户数据」
;  3) 始终恢复桌面壁纸（若曾应用「桌面背景」）并清理临时调试日志
; ----------------------------------------------------------------------------
[Code]
var
  DeleteUserData: Boolean;
  DataDirPage: TInputDirWizardPage;
  DataDirAutoValue: string;
  DataDirFromRegistry: Boolean;
  UninstallDataDir: string;

function CleanDir(const S: string): string;
begin
  Result := S;
  while (Length(Result) > 0) and (Result[Length(Result)] = '\') do
    SetLength(Result, Length(Result) - 1);
end;

function CurrentSiblingDataDir: string;
begin
  // 只在进入数据目录页之后调用；此时安装目录页已经存在，DirEdit 是可用的
  Result := CleanDir(WizardForm.DirEdit.Text) + '数据';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  // 从「选择安装位置」离开时，按当前安装目录推导数据目录默认值
  if (CurPageID = wpSelectDir) and (not DataDirFromRegistry) then begin
    DataDirPage.Values[0] := CurrentSiblingDataDir;
    DataDirAutoValue := DataDirPage.Values[0];
  end;
end;

function InstalledDataDir: string;
var
  S: string;
begin
  S := '';
  if RegQueryStringValue(HKCU, 'Software\ClassBulletinApp', 'DataDir', S) then
    Result := CleanDir(S)
  else
    Result := ExpandConstant('{userappdata}\ClassBulletinApp');
end;

procedure InitDataDirPage;
var
  S: string;
begin
  DataDirPage := CreateInputDirPage(wpSelectDir,
    '选择数据保存位置',
    '课表、设置、账号和备份将保存在这里',
    '建议放在剩余空间较大的盘。安装时会把旧数据复制过来，C 盘原目录会保留。',
    False, '');
  DataDirPage.Add('');
  // 升级安装沿用上次登记；全新安装先留空，离开安装目录页时再按当前安装目录推导
  S := '';
  DataDirFromRegistry := RegQueryStringValue(HKCU, 'Software\ClassBulletinApp', 'DataDir', S);
  if DataDirFromRegistry then
    DataDirPage.Values[0] := CleanDir(S)
  else
    DataDirPage.Values[0] := '';
end;

procedure InitializeWizard;
var
  FallbackDir: string;
begin
  // 无 D 盘兜底：DefaultDirName 指向 D:\ 时，若本机没有 D 盘，向导会停在不存在的路径。
  // 这里把安装目录拉回 C 盘用户目录（仅当 D 盘不存在、且用户没手改过目录时）。
  if not DirExists('D:\') then begin
    FallbackDir := AddBackslash(ExpandConstant('{localappdata}')) + 'Programs\{#MyAppName}';
    if CompareText(Trim(WizardForm.DirEdit.Text), Trim(ExpandConstant('D:\{#MyAppName}'))) = 0 then
      WizardForm.DirEdit.Text := FallbackDir;
  end;
  InitDataDirPage;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  S: string;
begin
  if DataDirPage = nil then Exit;
  if CurPageID = DataDirPage.ID then begin
    if not DataDirFromRegistry then begin
      S := CurrentSiblingDataDir;
      if (DataDirPage.Values[0] = '') or (DataDirPage.Values[0] = DataDirAutoValue) then
        DataDirPage.Values[0] := S;
      DataDirAutoValue := S;
    end;
  end;
end;

procedure CopyOldDataIfNeeded(const NewDir: string);
var
  OldDir, Cmd: string;
  RC: Integer;
begin
  OldDir := ExpandConstant('{userappdata}\ClassBulletinApp');
  if not DirExists(OldDir) then Exit;
  if CompareText(CleanDir(OldDir), CleanDir(NewDir)) = 0 then Exit;
  if FileExists(AddBackslash(NewDir) + 'settings.json') then Exit;
  ForceDirectories(NewDir);
  Cmd := '"' + OldDir + '\*" "' + NewDir + '\" /E /I /H /Y /K /Q';
  Exec('xcopy.exe', Cmd, '', SW_HIDE, ewWaitUntilTerminated, RC);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  D: string;
begin
  if CurStep = ssPostInstall then begin
    D := CleanDir(DataDirPage.Values[0]);
    if D = '' then D := CleanDir(ExpandConstant('{app}')) + '数据';
    CopyOldDataIfNeeded(D);
    ForceDirectories(D);
    RegWriteStringValue(HKCU, 'Software\ClassBulletinApp', 'DataDir', D);
  end;
end;

// 安装 / 升级前先结束常驻进程（关闭按钮只是隐藏，进程仍在托盘里占用文件）。
// 不结束的话升级时会撞上"文件正在使用"，要么弹窗要用户手动关，要么装到一半失败。
function InitializeSetup(): Boolean;
var
  RC: Integer;
begin
  Exec('taskkill.exe', '/f /im ClassBulletinApp.exe', '', SW_HIDE, ewWaitUntilTerminated, RC);
  Result := True;
end;

function InitializeUninstall(): Boolean;
var
  RC: Integer;
  Res: Integer;
begin
  UninstallDataDir := InstalledDataDir;

  // 程序常驻托盘（关闭只隐藏不退出），卸载前先强制结束，解除文件占用
  Exec('taskkill.exe', '/f /im ClassBulletinApp.exe', '', SW_HIDE, ewWaitUntilTerminated, RC);

  // ★ 静默卸载必须先返回：MsgBox 在 /VERYSILENT 下依然会弹窗，
  //   在无人值守 / 脚本批量卸载时就是永远卡住（实测卡死过一次）。
  if UninstallSilent then
  begin
    DeleteUserData := False;   // 静默卸载默认保留用户数据
    Result := True;
    exit;
  end;

  // 卸载窗体(UninstallProgressForm)不支持向导页，改用系统消息框询问。
  // 用 MB_YESNO + MB_DEFBUTTON2 让「否」(保留用户数据) 预聚焦，最安全，避免误删。
  Res := MsgBox('是否一并删除用户数据？' + #13#10#13#10 +
    '数据目录：' + UninstallDataDir + #13#10 +
    '包含：课表、设置、账号、作业公示、缺交名单、备份、桌面背景图。' + #13#10#13#10 +
    '• 选「是」：彻底无残留（删除程序及全部用户数据，重装需重新导入课表）' + #13#10 +
    '• 选「否」：仅删除程序，保留用户数据（重装免重新导入，推荐）',
    mbConfirmation, MB_YESNO or MB_DEFBUTTON2);

  // IDYES=彻底无残留；其余情况（含关闭对话框/默认回车）一律按「保留」处理
  DeleteUserData := (Res = IDYES);
  Result := True;
end;

procedure RestoreWallpaperIfApplied();
var
  PsPath, Ps: string;
  RC: Integer;
begin
  // 仅当「桌面背景」当前正生效时才恢复原始壁纸，避免误改用户原有壁纸
  Ps :=
    '$d = Join-Path $env:APPDATA "ClassBulletinApp"' + #13#10 +
    '$reg = Get-ItemProperty -Path "HKCU:\Software\ClassBulletinApp" -Name "DataDir" -ErrorAction SilentlyContinue' + #13#10 +
    'if ($reg -and $reg.DataDir) { $d = $reg.DataDir }' + #13#10 +
    '$set = Join-Path $d "settings.json"' + #13#10 +
    '$bp = Join-Path $d "desktop_backdrop.png"' + #13#10 +
    'if (-not (Test-Path $set)) { exit }' + #13#10 +
    '$s = Get-Content $set -Raw -Encoding UTF8 | ConvertFrom-Json' + #13#10 +
    '$saved = $s.SavedWallpaper' + #13#10 +
    '$cur = (Get-ItemProperty "HKCU:\Control Panel\Desktop").Wallpaper' + #13#10 +
    'if ($cur -and ($cur -replace [char]34, "") -eq ($bp -replace [char]34, "")) {' + #13#10 +
    '  Add-Type -TypeDefinition "using System;using System.Runtime.InteropServices;public class WB{[DllImport(\"user32.dll\")]public static extern int SystemParametersInfo(int a,int b,string c,int d);}"' + #13#10 +
    '  [WB]::SystemParametersInfo(20, 0, $(if ($saved) {$saved} else {""}), 3)' + #13#10 +
    '}';
  PsPath := ExpandConstant('{tmp}\restore_wp.ps1');
  if SaveStringToFile(PsPath, Ps, False) then
    Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -File "' + PsPath + '"', '', SW_HIDE, ewWaitUntilTerminated, RC);
end;

procedure DeleteWildcard(const Pattern: string);
var
  FindRec: TFindRec;
  Path: string;
begin
  if FindFirst(Pattern, FindRec) then begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then begin
          Path := AddBackslash(ExtractFilePath(Pattern)) + FindRec.Name;
          DeleteFile(Path);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurStep: TUninstallStep);
begin
  if CurStep = usUninstall then begin
    // 1) 仅在曾应用「桌面背景」时恢复原始壁纸
    RestoreWallpaperIfApplied();
    // 2) 始终清理临时调试日志
    DeleteWildcard(ExpandConstant('{localappdata}\Temp\ClassBulletinApp*.log'));
    // 3) 按用户在弹窗中的选择决定是否删除用户数据
    if UninstallSilent then
      DeleteUserData := False;   // 静默卸载默认保留用户数据
    if DeleteUserData then begin
      if UninstallDataDir <> '' then
        DelTree(UninstallDataDir, True, True, True);
      RegDeleteValue(HKCU, 'Software\ClassBulletinApp', 'DataDir');
      RegDeleteValue(HKCU, 'Software\ClassBulletinApp', 'InstalledModules');
    end;
  end;
end;
