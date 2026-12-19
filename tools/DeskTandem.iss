#define Product "并肩桌面"
#define Executable "DeskTandem\DeskTandem.Settings.exe"
[Setup]
AppId=MIN086.DeskTandem
AppName={#Product}
AppVersion={#ProductVersion}
AppPublisher=MIN086
AppPublisherURL=https://github.com/MIN086/DeskTandem
AppSupportURL=https://github.com/MIN086/DeskTandem/issues
VersionInfoVersion={#ProductVersion}.0
VersionInfoProductName=DeskTandem
DefaultDirName={localappdata}\Programs\DeskTandem
DisableDirPage=yes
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
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Messages]
SetupAppRunningError=请先结束桌面任务，关闭 %1 和连接它的智能体，再按确定继续安装。
UninstallAppRunningError=请先结束桌面任务，关闭 %1 和连接它的智能体，再按确定继续卸载。
ConfirmUninstall=要卸载 %1 并移除指向本安装目录的个人智能体接入项吗？项目共享配置会保留。

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; Flags: unchecked

[Files]
Source: "{#Payload}\DeskTandem\DeskTandem.exe"; DestDir: "{app}\DeskTandem"; Flags: ignoreversion
Source: "{#Payload}\{#Executable}"; DestDir: "{app}\DeskTandem"; Flags: ignoreversion
Source: "{#Payload}\DeskTandem.Viewer\anode.exe"; DestDir: "{app}\DeskTandem.Viewer"; Flags: ignoreversion
Source: "{#Payload}\DeskTandem.Viewer\LICENSE"; DestDir: "{app}\DeskTandem.Viewer"; Flags: ignoreversion
Source: "{#Payload}\anode\anode.exe"; DestDir: "{app}\anode"; Flags: ignoreversion
Source: "{#Payload}\anode\LICENSE"; DestDir: "{app}\anode"; Flags: ignoreversion
Source: "{#Payload}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#Product}"; Filename: "{app}\{#Executable}"; Check: not WizardNoIcons
Name: "{userdesktop}\{#Product}"; Filename: "{app}\{#Executable}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#Executable}"; Description: "打开并肩桌面(&O)"; Flags: nowait postinstall skipifsilent unchecked

[Code]
function WTSIsChildSessionsEnabled(var Enabled: Integer): Integer;
  external 'WTSIsChildSessionsEnabled@wtsapi32.dll stdcall delayload setuponly';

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
  Backup: array[0..3] of String;
  Installing: Boolean;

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
  Backup[3] := 'anode\anode.exe';
  for I := 0 to 3 do
  begin
    Source := ExpandConstant('{app}\') + Backup[I];
    if FileExists(Source) and not FileCopy(Source, ExpandConstant('{tmp}\previous-') + IntToStr(I), False) then
    begin
      Result := '无法备份现有程序，请检查安装目录权限和磁盘空间。';
      Exit;
    end;
  end;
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
    Installing := True;
  end;
  if Step = ssPostInstall then Installing := False;
end;

procedure DeinitializeSetup;
var
  I: Integer;
  Source: String;
begin
  if not Installing then Exit;
  for I := 0 to 3 do
  begin
    Source := ExpandConstant('{tmp}\previous-') + IntToStr(I);
    if FileExists(Source) and not FileCopy(Source, ExpandConstant('{app}\') + Backup[I], False) then
      SuppressibleMsgBox('无法恢复 ' + Backup[I] + '，请重新安装原版本。', mbError, MB_OK, IDOK);
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Choice, Code: Integer;
  Args, Problem: String;
begin
  if Step <> usUninstall then Exit;
  Args := 'uninstall';
  if not UninstallSilent then
  begin
    Choice := MsgBox('同时删除此 Windows 账户的设置、任务历史和保存的登录凭据吗？' + #13#10 +
      '所有副本共用这些数据。选择“否”保留，选择“取消”退出卸载。', mbConfirmation, MB_YESNOCANCEL or MB_DEFBUTTON2);
    if Choice = IDCANCEL then Abort;
    if Choice = IDYES then Args := Args + ' --purge';
  end;
  CreateMutex('Local\DeskTandem.Uninstall.v1');
  if CheckForMutexes('Local\DeskTandem.InUse.v1') then
  begin
    SuppressibleMsgBox('并肩桌面已重新启动，请先关闭再卸载。', mbError, MB_OK, IDOK);
    Abort;
  end;
  if not Exec(ExpandConstant('{app}\DeskTandem\DeskTandem.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Problem := '无法运行卸载检查。请修复安装后重试。'
  else case Code of
    0: Exit;
    2: Problem := '无法移除智能体接入项。请在设置中检查客户端命令行和注册状态后重试。';
    3: Problem := '个人数据未能全部清理。请检查用户目录和凭据管理器。';
  else
    Problem := '请先恢复中断的任务和自启动项，并检查用户数据目录权限。';
  end;
  SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
  Abort;
end;
