#ifndef MyVersion
  #define MyVersion "0.3.1"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\server"
#endif

#define AppName "OCEditor Server"
#define ServiceName "OCEditorServer"

[Setup]
AppId={{6C0D4F7A-2B91-4E4A-9E55-1C8A5B3D7F21}
AppName={#AppName}
AppVersion={#MyVersion}
AppPublisher=OCEditor
DefaultDirName={autopf}\OCEditorServer
DisableProgramGroupPage=yes
OutputDir=..\dist\installer
OutputBaseFilename=oceditor-server-{#MyVersion}-win-x64
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
UninstallDisplayName={#AppName} {#MyVersion}

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
Name: "{commonappdata}\OCEditor\server-data"; Permissions: system-full admins-full
Name: "{commonappdata}\OCEditor\server-data\tls"; Permissions: system-full admins-full

[Code]
var
  SecurityPage: TInputOptionWizardPage;
  AdminPage: TInputQueryWizardPage;

function DeleteServiceWithRetry(const ServiceName: String): Boolean;
var
  Attempt, ResultCode: Integer;
begin
  Result := False;
  // net stop 会阻塞等待服务真正停止，确保旧服务释放 oceditor.db / audit.db 后再迁移或重装。
  Exec('net.exe', 'stop ' + ServiceName, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  for Attempt := 1 to 5 do
  begin
    Exec('sc.exe', 'delete ' + ServiceName, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if ResultCode = 0 then
    begin
      Result := True;
      Exit;
    end;
    Sleep(1000);
  end;
end;

function CreateServiceWithRetry(const Command: String): Boolean;
var
  Attempt, ResultCode: Integer;
begin
  Result := False;
  for Attempt := 1 to 5 do
  begin
    if Exec('sc.exe', Command, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(1000);
  end;
end;

procedure InitializeWizard;
begin
  SecurityPage := CreateInputOptionPage(wpSelectTasks,
    '安全设置', '选择服务端的加密与网络访问方式',
    '自签证书用于 wss 加密；局域网访问会监听 0.0.0.0 并放行防火墙。', True, False);
  SecurityPage.Add('创建自签名 TLS 证书（推荐；局域网访问必须）');
  SecurityPage.Add('允许局域网访问（监听 0.0.0.0:4318 并添加防火墙规则）');
  SecurityPage.Values[0] := True;
  SecurityPage.Values[1] := True;

  AdminPage := CreateInputQueryPage(SecurityPage.ID,
    '管理员账号', '创建或重置服务端管理员',
    '全部留空则不创建账号。仅本机回环使用可留空；远程登录必须创建管理员。密码至少 8 位。');
  AdminPage.Add('用户名：', False);
  AdminPage.Add('密码：', True);
  AdminPage.Add('确认密码：', True);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  UserName, Password, Confirmation: String;
begin
  Result := True;
  if CurPageID <> AdminPage.ID then Exit;

  UserName := Trim(AdminPage.Values[0]);
  Password := AdminPage.Values[1];
  Confirmation := AdminPage.Values[2];
  if (UserName = '') and (Password = '') and (Confirmation = '') then Exit;

  if (UserName = '') or (Password = '') then
  begin
    MsgBox('用户名和密码必须同时填写，或全部留空。', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if Length(Password) < 8 then
  begin
    MsgBox('密码至少 8 位。', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if Password <> Confirmation then
  begin
    MsgBox('两次输入的密码不一致。', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if (Pos('"', UserName) > 0) or (Pos('"', Password) > 0) then
  begin
    MsgBox('用户名和密码不能包含英文双引号。', mbError, MB_OK);
    Result := False;
    Exit;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExePath, DataDir, TlsDir, CertPath, KeyPath, Hosts, ServiceArgs, Command: String;
  UseTls, Lan, HasAdmin, Ok: Boolean;
  ResultCode: Integer;
begin
  if CurStep <> ssPostInstall then Exit;

  ExePath := ExpandConstant('{app}\oceditor-server.exe');
  DataDir := ExpandConstant('{commonappdata}\OCEditor\server-data');
  UseTls := SecurityPage.Values[0];
  Lan := SecurityPage.Values[1];
  TlsDir := DataDir + '\tls';
  CertPath := TlsDir + '\server-cert.pem';
  KeyPath := TlsDir + '\server-key.pem';

  ForceDirectories(DataDir);
  ForceDirectories(TlsDir);

  // 升级前先停止旧服务并等待其退出，避免旧进程占用数据库导致新版本迁移/建管理员失败。
  Exec('net.exe', 'stop {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  if UseTls then
  begin
    Hosts := GetEnv('COMPUTERNAME') + ',localhost,127.0.0.1';
    Ok := Exec(ExePath,
      '--tls-generate "' + TlsDir + '" --tls-generate-host "' + Hosts + '" --tls-generate-days 3650',
      DataDir, SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if (not Ok) or (ResultCode <> 0) or (not FileExists(CertPath)) or (not FileExists(KeyPath)) then
    begin
      MsgBox('自签名证书生成失败，安装已中止。请确认 C:\ProgramData\OCEditor 可写后重试。', mbError, MB_OK);
      Abort;
    end;
  end;

  HasAdmin := (Trim(AdminPage.Values[0]) <> '') or (AdminPage.Values[1] <> '');
  if HasAdmin then
  begin
    Ok := Exec(ExePath,
      '--data-dir "' + DataDir + '" --admin-only --admin-user "' + Trim(AdminPage.Values[0]) +
      '" --admin-password "' + AdminPage.Values[1] + '"',
      DataDir, SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if (not Ok) or (ResultCode <> 0) then
    begin
      MsgBox('管理员账号创建失败，安装已中止。请确认数据目录可写后重试。', mbError, MB_OK);
      Abort;
    end;
  end;

  if Lan then
    ServiceArgs := '--host 0.0.0.0 --port 4318 --data-dir ' + DataDir
  else
    ServiceArgs := '--host 127.0.0.1 --port 4318 --data-dir ' + DataDir;
  if UseTls then
    ServiceArgs := ServiceArgs + ' --tls-cert ' + CertPath + ' --tls-key ' + KeyPath
  else if Lan then
    ServiceArgs := ServiceArgs + ' --allow-insecure';

  DeleteServiceWithRetry('{#ServiceName}');
  Command := 'create {#ServiceName} binPath= "' + ExePath + ' ' + ServiceArgs +
    '" start= auto DisplayName= "OCEditor Server"';
  if not CreateServiceWithRetry(Command) then
  begin
    MsgBox('创建 Windows 服务失败（sc 返回 ' + IntToStr(ResultCode) +
      '）。程序文件已安装，可稍后手动注册服务。', mbError, MB_OK);
  end
  else
  begin
    Exec('sc.exe', 'description {#ServiceName} "OCEditor 服务端（协议 v2）"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if (not Exec('sc.exe', 'start {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or
       (ResultCode <> 0) then
      MsgBox('服务已注册但启动失败（sc 返回 ' + IntToStr(ResultCode) +
        '）。请检查端口 4318 是否被占用、数据目录是否可写/旧服务是否已停止（迁移失败时服务端会拒绝启动），或用 services.msc 查看。',
        mbError, MB_OK);
  end;

  if Lan then
  begin
    Exec('netsh.exe', 'advfirewall firewall delete rule name="OCEditor Server"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('netsh.exe',
      'advfirewall firewall add rule name="OCEditor Server" dir=in action=allow protocol=TCP localport=4318 profile=any',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;
  Exec('sc.exe', 'stop {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('sc.exe', 'delete {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('netsh.exe', 'advfirewall firewall delete rule name="OCEditor Server"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;
