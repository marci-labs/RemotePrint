; RemotePrint 服务端的安装程序，同一个脚本编出两个包：完整包带着 LibreOffice，给从零安装用；升级包不带，LibreOffice 不必随每次发版重新分发。
; 用 installer\build.ps1 编译，它传入版本号、发布目录和验证过的 LibreOffice 版本，编完整包时再传入 FullPackage 和随包的官方安装包的位置。
; 行为与 docs\DEPLOYMENT.md 的「服务端」一章对应：装文件、（完整包）装 LibreOffice、注册并启动 Windows 服务、放行入站端口。
; 服务名、启动类型、失败后重启的设置、防火墙规则名都和手工部署的命令一致，改这里的时候一起改文档。

#include "Common.iss"

#define ServerExe "RemotePrint.Server.exe"

; 验证过的 LibreOffice 版本由 build.ps1 传入
#ifndef LibreOfficeVersion
  #error LibreOfficeVersion 没有传入：用 installer\build.ps1 编译
#endif

#ifdef FullPackage
; 完整包才带着随包的官方安装包，它的文件名和位置也由 build.ps1 传入
#ifndef LibreOfficeMsiName
  #error LibreOfficeMsiName 没有传入：用 installer\build.ps1 编译
#endif
#ifndef LibreOfficeMsi
  #error LibreOfficeMsi 没有传入：用 installer\build.ps1 编译
#endif
#endif

[Setup]
; 装过一次之后，升级和卸载都靠这个标识认出同一个产品，不能改
AppId={{78EB10AD-37BE-41D1-995F-E9FB63BBCD2A}
AppName={#MyAppName} 服务端
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} 服务端 {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName} 服务端
DefaultDirName={autopf}\RemotePrint\Server
DefaultGroupName=RemotePrint
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#ServerExe}
OutputDir=..\artifacts\installers
#ifdef FullPackage
OutputBaseFilename=RemotePrint-Server-Setup-Full-{#MyAppVersion}
#else
OutputBaseFilename=RemotePrint-Server-Setup-{#MyAppVersion}
#endif
; 程序是 win-x64 的自包含发布，随包的 LibreOffice 也是 x64 的，只能装在 64 位 Windows 10 及以上
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
PrivilegesRequired=admin
; 正在运行的服务由下面的代码先停掉再换文件，不交给安装程序的「关闭应用程序」去处理
CloseApplications=no
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
chinesesimplified.OtherTasks=其它选项：
chinesesimplified.FirewallTask=放行入站端口 53980（TCP）(&F)
chinesesimplified.FirewallTaskNote=不勾选的话服务端照常运行，但其它电脑连不上它，要手工放行端口（见部署文档）。
chinesesimplified.InstallAborted=安装已取消，没有改动任何东西。
#ifdef FullPackage
chinesesimplified.InstallingLibreOffice=正在安装 LibreOffice %1，需要一两分钟……
chinesesimplified.LibreOfficeFailed=LibreOffice 没有安装成功（msiexec 的退出码是 %1）。服务端可以先处理 PDF；Word 和 Excel 文档要等 LibreOffice 装好之后才行。详见安装日志。
#else
chinesesimplified.NoLibreOffice=这台电脑上没有找到 LibreOffice。%n%n这个安装包是升级包，不带 LibreOffice：装完之后服务端只能处理 PDF，Word 和 Excel 文档要等装好 LibreOffice 才行。%n%n之后可以用完整包（RemotePrint-Server-Setup-Full-%1.exe）重新运行一次，或者单独安装 LibreOffice；装好之后不用重启服务。%n%n继续安装吗？
#endif
chinesesimplified.ServiceFailed=Windows 服务没有注册成功（退出码 %1）。请用 /LOG 参数重新运行一次，把日志发给维护人员。
chinesesimplified.ServiceNotRunning=服务 %1 没有在 30 秒内启动。到 Windows 的「服务」里查看它的状态，或者看 %2 下的日志。
chinesesimplified.FirewallFailed=入站规则没有加成功（退出码 %1）。其它电脑会连不上服务端，请手工放行 TCP 端口 53980（见部署文档）。
chinesesimplified.UninstallTitle=卸载 %1
chinesesimplified.RemoveDataDir=数据目录 %1%n%n里面有作业记录和设备登记。不保留的话会连同它一起删除，删掉之后这些记录就找不回来了。
chinesesimplified.KeepDataDir=保留数据目录（作业记录和设备登记）(&K)
chinesesimplified.UninstallNow=卸载(&U)

[Tasks]
Name: "firewall"; Description: "{cm:FirewallTask}"; GroupDescription: "{cm:OtherTasks}"

[Files]
; 发布产物里带着调试符号（.pdb），不装到现场去
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef FullPackage
; LibreOffice 的官方安装包只解到临时目录里供安装时使用，不装进程序目录；它自己已经压缩过，不再压一遍
Source: "{#LibreOfficeMsi}"; Flags: dontcopy nocompression
#endif
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; DestName: "THIRD-PARTY-NOTICES.txt"; Flags: ignoreversion

[Registry]
; 记下安装位置，以及防火墙规则是不是本安装程序加的（卸载时只删自己加的那条）。卸载时整个键一起删掉
Root: HKLM; Subkey: "Software\RemotePrint\Server"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"; Flags: uninsdeletekey

[UninstallDelete]
; 服务端不往程序目录里写东西；万一有残留，卸载时一并清掉。数据目录在 ProgramData，由卸载程序另外处理
Type: filesandordirs; Name: "{app}"

[Code]
const
  ServiceName = 'RemotePrint.Server';
  ServiceKey = 'System\CurrentControlSet\Services\RemotePrint.Server';
  ServiceDescription = 'RemotePrint 打印服务端';
  FirewallRuleName = 'RemotePrint';
  FirewallPort = '53980';
  SettingsKey = 'Software\RemotePrint\Server';
  UninstallRoot = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';
  // sc.exe 报告的服务状态：1 已停止，4 正在运行
  ServiceStopped = 1;
  ServiceRunning = 4;
  BM_CLICK = $00F5;

var
  ServiceArguments: string;      // 上一次注册服务时在程序路径后面带的参数，重新注册时原样带回去
#ifdef FullPackage
  NeedsLibreOffice: Boolean;
#endif
  FirewallRuleIsOurs: Boolean;   // 卸载时用：入站规则是不是本安装程序加的，只有是才移除
  RemoveData: Boolean;
  PostInstallFailed: Boolean;    // 安装完成后的步骤有一件没做成，退出码用它区分
  WithoutLibreOffice: Boolean;   // 升级包装在没有 LibreOffice 的电脑上做全新安装：装完只能处理 PDF，退出码用它提示

// 运行系统目录里的一个命令，等它结束。退出码通过参数返回
function RunSystem(const Exe, Params: string; var ExitCode: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\') + Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
end;

// 服务当前的状态（见上面的常量）。查询失败说明服务不存在，返回 0
function ServiceState: Integer;
var
  ExitCode: Integer;
  Output: TExecOutput;
  I, Colon: Integer;
  Line: string;
begin
  Result := 0;
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\sc.exe'), 'query ' + ServiceName, '', SW_SHOWNORMAL,
    ewWaitUntilTerminated, ExitCode, Output) then
    Exit;
  if ExitCode <> 0 then
    Exit;
  for I := 0 to GetArrayLength(Output.StdOut) - 1 do
  begin
    Line := Output.StdOut[I];
    if Pos('STATE', Line) > 0 then
    begin
      Colon := Pos(':', Line);
      Result := StrToIntDef(Trim(Copy(Line, Colon + 1, 2)), 0);
      Exit;
    end;
  end;
end;

// 等服务进入指定的状态。等不到返回 False
function WaitForService(State: Integer; Seconds: Integer): Boolean;
var
  Tries: Integer;
begin
  Result := False;
  for Tries := 1 to Seconds * 2 do
  begin
    if ServiceState = State then
    begin
      Result := True;
      Exit;
    end;
    Sleep(500);
  end;
end;

procedure StopService;
var
  ExitCode: Integer;
begin
  if ServiceState = 0 then
    Exit;
  Log('停止服务 ' + ServiceName);
  RunSystem('sc.exe', 'stop ' + ServiceName, ExitCode);
  if not WaitForService(ServiceStopped, 60) then
    Log('服务 ' + ServiceName + ' 在 60 秒内没有停下来');
end;

// 读出上一次注册服务时带的参数（比如 --data-dir）。升级或者从 zip 包的手工部署换到安装包时服务会重新注册，参数不能丢
function ReadServiceArguments: string;
var
  ImagePath, Tail: string;
  CloseQuote, ExeEnd: Integer;
begin
  Result := '';
  if not RegQueryStringValue(HKLM, ServiceKey, 'ImagePath', ImagePath) then
    Exit;
  if (Length(ImagePath) > 0) and (ImagePath[1] = '"') then
  begin
    // 路径带引号：引号之后是参数
    Tail := Copy(ImagePath, 2, Length(ImagePath));
    CloseQuote := Pos('"', Tail);
    if CloseQuote > 0 then
      Result := Trim(Copy(Tail, CloseQuote + 1, Length(Tail)));
  end
  else
  begin
    // 路径不带引号：.exe 之后是参数
    ExeEnd := Pos('.exe', Lowercase(ImagePath));
    if ExeEnd > 0 then
      Result := Trim(Copy(ImagePath, ExeEnd + 4, Length(ImagePath)));
  end;
  if Result <> '' then
    Result := ' ' + Result;
end;

// 注册服务并设成自动启动。服务刚被删除时 Windows 可能还留着「待删除」的标记，所以要重试几次。失败时 ExitCode 是 sc.exe 的退出码
function CreateService(var ExitCode: Integer): Boolean;
var
  Tries: Integer;
  BinPath, Params: string;
begin
  // BinPath 是「带引号的程序路径 + 参数」，也就是服务 ImagePath 的最终内容，直接跟在 binPath= 后面
  BinPath := '"' + ExpandConstant('{app}') + '\{#ServerExe}"' + ServiceArguments;
  Params := 'create ' + ServiceName + ' binPath= ' + BinPath + ' start= auto';
  Log('注册服务：sc.exe ' + Params);
  for Tries := 1 to 20 do
  begin
    // 防回归警示：不能再给 BinPath 包一层引号。多一层时 sc.exe 返回 1639（命令行无效）、服务建不出来；
    // 而非提权运行时它在打开服务管理器那一步就报拒绝访问，走不到解析命令行，在开发机上测不出来
    Result := RunSystem('sc.exe', Params, ExitCode) and (ExitCode = 0);
    if Result then
      Exit;
    Sleep(500);
  end;
end;

// 在注册表的一个视图里找 LibreOffice，返回它的版本（比如 26.8.3.1）；没装返回空串
function FindLibreOfficeInView(Root: Integer): string;
var
  Names: TArrayOfString;
  I: Integer;
  Key, DisplayName: string;
begin
  Result := '';
  if not RegGetSubkeyNames(Root, UninstallRoot, Names) then
    Exit;
  for I := 0 to GetArrayLength(Names) - 1 do
  begin
    Key := UninstallRoot + '\' + Names[I];
    if RegQueryStringValue(Root, Key, 'DisplayName', DisplayName) and (Pos('LibreOffice ', DisplayName) = 1) then
    begin
      Result := '?';
      if RegQueryStringValue(Root, Key, 'DisplayVersion', DisplayName) then
        Result := DisplayName;
      Exit;
    end;
  end;
end;

function FindLibreOffice: string;
begin
  Result := FindLibreOfficeInView(HKLM64);
  if Result = '' then
    Result := FindLibreOfficeInView(HKLM32);
end;

// 安装完成后的某一步没有成功（装 LibreOffice、注册或启动服务、放行端口）：记进日志、告诉用户，
// 并让安装程序以自定义的退出码结束。静默安装没有人看界面，全靠退出码知道成没成
procedure ReportProblem(const Text: string);
begin
  PostInstallFailed := True;
  Log('错误：' + Text);
  SuppressibleMsgBox(Text, mbError, MB_OK, IDOK);
end;

#ifdef FullPackage
// 静默安装随包的 LibreOffice，返回 msiexec 的退出码（0 和 3010 表示成功）
function InstallLibreOffice: Integer;
var
  ExitCode: Integer;
  Msi: string;
begin
  // 把随包的官方安装包解到临时目录里
  ExtractTemporaryFile('{#LibreOfficeMsiName}');
  Msi := ExpandConstant('{tmp}\{#LibreOfficeMsiName}');
  Log('安装 LibreOffice：' + Msi);
  if not WizardSilent then
    WizardForm.StatusLabel.Caption := FmtMessage(CustomMessage('InstallingLibreOffice'), ['{#LibreOfficeVersion}']);
  // 不建桌面快捷方式、不抢 Word 和 Excel 文件的关联、不联网检查更新
  RunSystem('msiexec.exe', '/i "' + Msi + '" /qn /norestart ALLUSERS=1 CREATEDESKTOPLINK=0 REGISTER_NO_MSO_TYPES=1 ISCHECKFORPRODUCTUPDATES=0', ExitCode);
  // 3010 表示装好了但要求重启；这里不需要重启
  Result := ExitCode;
end;
#endif

procedure AddFirewallRule;
var
  ExitCode: Integer;
  DeleteParams, AddParams: string;
begin
  // 同名的规则先删掉再加，不然会加出重复的
  DeleteParams := 'advfirewall firewall delete rule name="' + FirewallRuleName + '" protocol=tcp localport=' + FirewallPort;
  AddParams := 'advfirewall firewall add rule name="' + FirewallRuleName + '" dir=in action=allow protocol=TCP localport=' + FirewallPort;
  RunSystem('netsh.exe', DeleteParams, ExitCode);
  Log('加入站规则：netsh ' + AddParams);
  if not RunSystem('netsh.exe', AddParams, ExitCode) or (ExitCode <> 0) then
    ReportProblem(FmtMessage(CustomMessage('FirewallFailed'), [IntToStr(ExitCode)]))
  else
    // 记下这条规则是安装程序加的；卸载程序据此决定要不要移除它
    RegWriteStringValue(HKLM, SettingsKey, 'FirewallRule', FirewallPort);
end;

// 返回非空的字符串表示中止安装，字符串就是给用户看的原因
function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  Installed: string;
begin
  Result := '';
  ServiceArguments := ReadServiceArguments;
  Installed := FindLibreOffice;
#ifdef FullPackage
  NeedsLibreOffice := Installed = '';
  if NeedsLibreOffice then
    Log('没有找到 LibreOffice，将安装随包的 {#LibreOfficeVersion}')
  else if Pos('{#LibreOfficeVersion}', Installed) = 1 then
    Log('找到 LibreOffice ' + Installed + '，验证过的版本是 {#LibreOfficeVersion}')
  else
    Log('找到 LibreOffice ' + Installed + '，和验证过的版本 {#LibreOfficeVersion} 不同：不改动它，服务端会用它来转换 Word 和 Excel 文档，转换结果可能略有差别');
#else
  // 升级包不带 LibreOffice，装到没有它的电脑上时服务端只能处理 PDF。全新安装要让人知道这件事；
  // 已经装过服务端的按升级处理，只记日志（那台机器可能是用 --libreoffice 指定了装在别处的 LibreOffice）
  if Installed <> '' then
    Log('找到 LibreOffice ' + Installed + '，验证过的版本是 {#LibreOfficeVersion}；升级包不改动它')
  else if ServiceState <> 0 then
    Log('没有找到 LibreOffice；这台电脑上已经装有 RemotePrint 服务端，按升级处理')
  else
  begin
    Log('没有找到 LibreOffice：装完之后服务端只能处理 PDF，Word 和 Excel 文档要等装好 LibreOffice 才行');
    // 静默安装时没有人可以问，只记日志，照常继续
    if WizardSilent or (MsgBox(FmtMessage(CustomMessage('NoLibreOffice'), ['{#MyAppVersion}']), mbConfirmation, MB_YESNO) = IDYES) then
      WithoutLibreOffice := True
    else
    begin
      Log('没有继续安装：向导结束，没有改动任何东西');
      // 选「否」就是不想装。只返回字符串的话，Inno Setup 会停在本页等人点「取消」；在准备页上点「取消」不会再提问，
      // 退出码是 7，所以等本函数返回、页面切过去之后替使用者点一下（消息排队后才处理）
      PostMessage(WizardForm.CancelButton.Handle, BM_CLICK, 0, 0);
      Result := CustomMessage('InstallAborted');
    end;
  end;
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExitCode: Integer;
begin
  if CurStep = ssInstall then
    // 服务运行着的时候程序文件被占用，换不了
    StopService
  else if CurStep = ssPostInstall then
  begin
#ifdef FullPackage
    // LibreOffice 没装成也继续注册服务：没有它服务端照样能打 PDF
    if NeedsLibreOffice then
    begin
      ExitCode := InstallLibreOffice;
      if (ExitCode <> 0) and (ExitCode <> 3010) then
        ReportProblem(FmtMessage(CustomMessage('LibreOfficeFailed'), [IntToStr(ExitCode)]));
    end;
#endif
    // 防回归警示：升级和覆盖安装时服务已经登记过，必须先删掉再创建，否则 sc.exe create 报 1073（服务已存在）、
    // 安装以退出码 10 结束。服务在复制文件之前（ssInstall）已经停掉；创建时的重试覆盖「待删除标记还没清掉」的那一小段。
    // 第一次安装之后才走得到这里，非提权运行时 sc.exe 在打开服务管理器那一步就报拒绝访问，开发机上测不出来
    if ServiceState <> 0 then
    begin
      Log('删除已有的服务登记：sc.exe delete ' + ServiceName);
      RunSystem('sc.exe', 'delete ' + ServiceName, ExitCode);
    end;
    if not CreateService(ExitCode) then
      ReportProblem(FmtMessage(CustomMessage('ServiceFailed'), [IntToStr(ExitCode)]))
    else
    begin
      RunSystem('sc.exe', 'description ' + ServiceName + ' "' + ServiceDescription + '"', ExitCode);
      // 异常退出后 5 秒自动重启
      RunSystem('sc.exe', 'failure ' + ServiceName + ' reset= 86400 actions= restart/5000/restart/5000/restart/5000', ExitCode);
      RunSystem('sc.exe', 'start ' + ServiceName, ExitCode);
      if not WaitForService(ServiceRunning, 30) then
        ReportProblem(FmtMessage(CustomMessage('ServiceNotRunning'), [ServiceName, ExpandConstant('{commonappdata}\RemotePrint')]));
    end;
    if WizardIsTaskSelected('firewall') then
      AddFirewallRule;
  end;
end;

// 安装完成后的步骤有一件没做成时返回 10（安装程序自己的退出码只到 8，不会混淆）。
// 升级包装在没有 LibreOffice 的电脑上做全新安装、其余都顺利时返回 11：装好了、服务在运行，但只能处理 PDF
function GetCustomSetupExitCode: Integer;
begin
  if PostInstallFailed then
    Result := 10
  else if WithoutLibreOffice then
    Result := 11
  else
    Result := 0;
end;

// 卸载一开始就读下防火墙规则是不是安装程序加的：[Registry] 的清理会把记着这件事的键删掉。
// 静默卸载用 /DELETEDATA=1 表示连数据目录一起删，不问。界面卸载时机器上有数据目录才问，只问一次：一个带
// 「保留数据目录」复选框的小窗，默认不勾（也就是默认删除）。这之后安装程序还会弹它自带的「确认要移除」和
// 最后的提示，所以点「卸载」之后改用 /SILENT 重新启动一次卸载程序（只剩进度窗口），选择用 /DELETEDATA 带过去
function InitializeUninstall: Boolean;
var
  DataDir, Params, LogFile: string;
  Form: TSetupForm;
  Text: TNewStaticText;
  KeepDataBox: TNewCheckBox;
  UninstallButton, CancelButton: TNewButton;
  ExitCode: Integer;
begin
  Result := True;
  FirewallRuleIsOurs := RegValueExists(HKLM, SettingsKey, 'FirewallRule');
  RemoveData := ExpandConstant('{param:DELETEDATA|0}') = '1';
  DataDir := ExpandConstant('{commonappdata}\RemotePrint');
  if UninstallSilent or RemoveData or not DirExists(DataDir) then
    Exit;
  Form := CreateCustomForm(420, 160, True, True);
  try
    Form.Caption := FmtMessage(CustomMessage('UninstallTitle'), ['{#MyAppName} 服务端']);
    Text := TNewStaticText.Create(Form);
    Text.Parent := Form;
    Text.SetBounds(ScaleX(16), ScaleY(14), ScaleX(388), ScaleY(72));
    Text.AutoSize := False;
    Text.WordWrap := True;
    Text.Caption := FmtMessage(CustomMessage('RemoveDataDir'), [DataDir]);
    KeepDataBox := TNewCheckBox.Create(Form);
    KeepDataBox.Parent := Form;
    KeepDataBox.SetBounds(ScaleX(16), ScaleY(92), ScaleX(388), ScaleY(20));
    KeepDataBox.Caption := CustomMessage('KeepDataDir');
    UninstallButton := TNewButton.Create(Form);
    UninstallButton.Parent := Form;
    UninstallButton.SetBounds(ScaleX(222), ScaleY(120), ScaleX(90), ScaleY(27));
    UninstallButton.Caption := CustomMessage('UninstallNow');
    UninstallButton.ModalResult := mrOk;
    UninstallButton.Default := True;
    CancelButton := TNewButton.Create(Form);
    CancelButton.Parent := Form;
    CancelButton.SetBounds(ScaleX(316), ScaleY(120), ScaleX(90), ScaleY(27));
    CancelButton.Caption := SetupMessage(msgButtonCancel);
    CancelButton.ModalResult := mrCancel;
    CancelButton.Cancel := True;
    Form.ActiveControl := KeepDataBox;
    if Form.ShowModal <> mrOk then
    begin
      Log('取消卸载');
      Result := False;
      Exit;
    end;
    RemoveData := not KeepDataBox.Checked;
  finally
    Form.Free;
  end;
  Params := '/SILENT /SUPPRESSMSGBOXES /NORESTART';
  if RemoveData then
  begin
    Log('界面卸载：连数据目录一起删除');
    Params := Params + ' /DELETEDATA=1';
  end
  else
    Log('界面卸载：保留数据目录');
  // 接手的那个不能和本进程写同一个日志文件，所以另起一个名字
  LogFile := ExpandConstant('{param:LOG|}');
  if LogFile <> '' then
    Params := Params + ' /LOG="' + ChangeFileExt(LogFile, '') + '-relaunch.log"';
  // 重新启动的那个接手；万一启动不了就在本进程里照旧继续，那时还会看到安装程序自带的确认框
  if Exec(ExpandConstant('{uninstallexe}'), Params, '', SW_SHOWNORMAL, ewNoWait, ExitCode) then
    Result := False;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  StopService;
  Log('删除服务 ' + ServiceName);
  RunSystem('sc.exe', 'delete ' + ServiceName, ExitCode);
  if FirewallRuleIsOurs then
  begin
    Log('移除入站规则 ' + FirewallRuleName);
    RunSystem('netsh.exe', 'advfirewall firewall delete rule name="' + FirewallRuleName + '" protocol=tcp localport=' + FirewallPort, ExitCode);
  end;
  if RemoveData then
  begin
    Log('删除数据目录');
    DelTree(ExpandConstant('{commonappdata}\RemotePrint'), True, True, True);
  end;
end;
