#define Product "并肩桌面"
#define Executable "DeskTandem\DeskTandem.Settings.exe"
#define Preferences "Software\DeskTandem"
#define DesktopTask 'Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"'
[Setup]
AppId=MIN086.DeskTandem
AppName={#Product}
AppVersion={#ProductVersion}
AppPublisher=MIN086
AppPublisherURL=https://github.com/MIN086/DeskTandem
AppSupportURL=https://github.com/MIN086/DeskTandem/issues
VersionInfoVersion={#ProductVersion}.0
VersionInfoProductName=DeskTandem
DefaultDirName={reg:HKCU\{#Preferences},InstallDir|{localappdata}\Programs\DeskTandem}
DisableDirPage=auto
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
MinVersion=10.0
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
WizardStyle=modern
UninstallDisplayIcon={app}\{#Executable}
AppMutex=Local\DeskTandem.InUse.v1
SetupMutex=Local\DeskTandem.Setup.v1
CloseApplications=no
RestartApplications=no
Compression=lzma2/fast
SolidCompression=yes
#ifdef SignedBuild
SignTool=local
SignedUninstaller=yes
SignToolRetryCount=0
#else
AppVerName={#Product} {#ProductVersion}（未签名测试版）
#endif

[Languages]
Name: "zh"; MessagesFile: "{#Payload}\ChineseSimplified.isl"

[Messages]
SetupAppRunningError=请先结束桌面任务，关闭 %1 和连接它的智能体，再按确定继续安装。
UninstallAppRunningError=请先结束桌面任务，关闭 %1 和连接它的智能体，再按确定继续卸载。
ConfirmUninstall=要卸载 %1 并移除指向本安装目录的个人智能体接入项和未改动的 Skill 吗？项目共享配置会保留。

[Tasks]
; Set the initial state before Inno applies upgrade and command-line choices.
{#DesktopTask}; Check: RememberedDesktopIcon
{#DesktopTask}; Check: not RememberedDesktopIcon; Flags: unchecked

[Registry]
Root: HKCU; Subkey: "{#Preferences}"; ValueName: "InstallDir"; ValueType: string; ValueData: "{app}"; Flags: uninsdeletekeyifempty
Root: HKCU; Subkey: "{#Preferences}"; ValueName: "DesktopIcon"; ValueType: dword; ValueData: "1"; Tasks: desktopicon
Root: HKCU; Subkey: "{#Preferences}"; ValueName: "DesktopIcon"; ValueType: dword; ValueData: "0"; Tasks: not desktopicon

[Dirs]
; A packaged client that creates this folder first gets a private copy nobody else can see.
Name: "{localappdata}\DeskTandem"

[Files]
Source: "{#Payload}\DeskTandem\DeskTandem.exe"; DestDir: "{app}\DeskTandem"; Flags: ignoreversion
Source: "{#Payload}\{#Executable}"; DestDir: "{app}\DeskTandem"; Flags: ignoreversion
Source: "{#Payload}\DeskTandem.Viewer\anode.exe"; DestDir: "{app}\DeskTandem.Viewer"; Flags: ignoreversion
Source: "{#Payload}\DeskTandem.Viewer\LICENSE"; DestDir: "{app}\DeskTandem.Viewer"; Flags: ignoreversion
Source: "{#Payload}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#Product}"; Filename: "{app}\{#Executable}"; Check: not WizardNoIcons
Name: "{userdesktop}\{#Product}"; Filename: "{app}\{#Executable}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#Executable}"; Description: "打开并肩桌面(&O)"; Flags: nowait postinstall skipifsilent unchecked

[Code]
function WTSIsChildSessionsEnabled(var Enabled: Integer): Integer;
  external 'WTSIsChildSessionsEnabled@wtsapi32.dll stdcall delayload setuponly';

function RememberedDesktopIcon: Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(HKCU, '{#Preferences}', 'DesktopIcon', Value) and (Value = 1);
end;

procedure InitializeWizard;
var
  Disabled: Cardinal;
  Enabled: Integer;
begin
  if not RegQueryDWordValue(HKLM, 'SYSTEM\CurrentControlSet\Control\Terminal Server',
      'fDenyTSConnections', Disabled) or (Disabled <> 0) or
      (WTSIsChildSessionsEnabled(Enabled) = 0) or (Enabled = 0) then
    WizardForm.ReadyLabel.Caption :=
      '检测到远程桌面或子会话尚未就绪。安装后请按使用指南完成首次配置。安装不会修改 Windows 远程桌面设置。';
end;

var
  Backup: array[0..2] of String;
  Installing, RemoveOldIcon: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I: Integer;
  Source: String;
begin
  Result := '';
  if FileExists(ExpandConstant('{localappdata}\DeskTandem\startup-backup.json')) then
  begin
    Result := '请在并肩桌面中还原上次中断的自启动项，再重新安装。';
    Exit;
  end;
  Backup[0] := 'DeskTandem\DeskTandem.exe';
  Backup[1] := '{#Executable}';
  Backup[2] := 'DeskTandem.Viewer\anode.exe';
  for I := 0 to 2 do
  begin
    Source := ExpandConstant('{app}\') + Backup[I];
    if FileExists(Source) and not FileCopy(Source, ExpandConstant('{tmp}\previous-') + IntToStr(I), False) then
    begin
      Result := '无法备份现有程序，请检查安装目录权限和磁盘空间。';
      Exit;
    end;
  end;
end;

procedure RemoveDesktopShortcut;
var
  Path: String;
  Shell, Link: Variant;
begin
  Path := ExpandConstant('{userdesktop}\{#Product}.lnk');
  if not FileExists(Path) then Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Link := Shell.CreateShortcut(Path);
    if (CompareText(Link.TargetPath, ExpandConstant('{app}\{#Executable}')) <> 0) or
       (Link.Arguments <> '') then Exit;
    if DeleteFile(Path) then Exit;
  except
    Log(GetExceptionMessage);
  end;
  SuppressibleMsgBox('未能移除桌面快捷方式，请手动检查。', mbInformation, MB_OK, IDOK);
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step = ssInstall then
  begin
    if CheckForMutexes('Local\DeskTandem.InUse.v1') then
    begin
      SuppressibleMsgBox('并肩桌面已重新启动，请先关闭再安装。', mbError, MB_OK, IDOK);
      Abort;
    end;
    RemoveOldIcon := RememberedDesktopIcon and not WizardIsTaskSelected('desktopicon') and
      FileExists(ExpandConstant('{app}\{#Executable}'));
    Installing := True;
  end;
  if Step = ssPostInstall then
  begin
    Installing := False;
    if RemoveOldIcon then RemoveDesktopShortcut;
    { Version 0.1.0 also installed the unmodified Anode, which nothing uses. }
    DeleteFile(ExpandConstant('{app}\anode\anode.exe'));
    DeleteFile(ExpandConstant('{app}\anode\LICENSE'));
    RemoveDir(ExpandConstant('{app}\anode'));
  end;
end;

procedure DeinitializeSetup;
var
  I: Integer;
  Source: String;
begin
  if not Installing then Exit;
  for I := 0 to 2 do
  begin
    Source := ExpandConstant('{tmp}\previous-') + IntToStr(I);
    if FileExists(Source) and not FileCopy(Source, ExpandConstant('{app}\') + Backup[I], False) then
      SuppressibleMsgBox('无法恢复 ' + Backup[I] + '，请重新安装原版本。', mbError, MB_OK, IDOK);
  end;
end;

var
  PurgeData: Boolean;

procedure InitializeUninstallProgressForm;
var
  Choice: Integer;
begin
  if UninstallSilent then Exit;
  { Ask before the progress form is shown so it cannot take focus from the default button. }
  Choice := MsgBox('同时删除此 Windows 账户的安装偏好、设置、任务历史、运行日志和保存的登录凭据吗？' + #13#10 +
    '所有副本共用这些数据。选择“否”保留，选择“取消”退出卸载。', mbConfirmation, MB_YESNOCANCEL or MB_DEFBUTTON2);
  if (Choice <> IDYES) and (Choice <> IDNO) then Abort;
  PurgeData := Choice = IDYES;
end;

function RemovePreference(Name: String): Boolean;
begin
  Result := not RegValueExists(HKCU, '{#Preferences}', Name) or RegDeleteValue(HKCU, '{#Preferences}', Name);
end;

{ Inno tries each file once and still reports success if another program has it open. }
procedure DeleteProgram(Name: String);
var
  Path: String;
  Attempt: Integer;
begin
  Path := ExpandConstant('{app}\') + Name;
  for Attempt := 1 to 40 do
  begin
    if not FileExists(Path) or DeleteFile(Path) then Exit;
    Sleep(250);
  end;
  Log('Still in use: ' + Path);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Code: Integer;
  Args, Problem: String;
begin
  if Step <> usUninstall then Exit;
  Args := 'uninstall';
  if PurgeData then Args := Args + ' --purge';
  CreateMutex('Local\DeskTandem.Uninstall.v1');
  if CheckForMutexes('Local\DeskTandem.InUse.v1') then
  begin
    SuppressibleMsgBox('并肩桌面已重新启动，请先关闭再卸载。', mbError, MB_OK, IDOK);
    Abort;
  end;
  if not Exec(ExpandConstant('{app}\DeskTandem\DeskTandem.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Problem := '无法运行卸载检查。请修复安装后重试。'
  else case Code of
    0: begin
      if PurgeData then
        if not (RemovePreference('InstallDir') and RemovePreference('DesktopIcon')) then
          Problem := '未能清除安装偏好，请检查当前账户的注册表权限。';
      if Problem = '' then
      begin
        DeleteProgram('DeskTandem.Viewer\anode.exe');
        DeleteProgram('{#Executable}');
        DeleteProgram('DeskTandem\DeskTandem.exe');
        Exit;
      end;
    end;
    2: Problem := '无法移除智能体接入项或 Skill。请在设置的“智能体”页检查客户端命令行、注册和 Skill 状态后重试。';
    3: Problem := '个人数据未能全部清理。请检查用户目录和凭据管理器。';
  else
    Problem := '请先恢复中断的任务和自启动项，并检查用户数据目录权限。';
  end;
  SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
  Abort;
end;
