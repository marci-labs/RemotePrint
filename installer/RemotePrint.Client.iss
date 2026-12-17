; RemotePrint 客户端的安装程序。用 installer\build.ps1 编译，它传入版本号和发布目录。
; 行为与 docs\DEPLOYMENT.md 的「客户端」一章对应，改这里的时候一起改文档。

#include "Common.iss"

#define ClientExe "RemotePrint.Client.exe"

[Setup]
; 装过一次之后，升级和卸载都靠这个标识认出同一个产品，不能改
AppId={{4849CC23-7E40-481C-ACB6-4F643710E652}
AppName={#MyAppName} 客户端
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} 客户端 {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName} 客户端
DefaultDirName={autopf}\RemotePrint\Client
DefaultGroupName=RemotePrint
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#ClientExe}
OutputDir=..\artifacts\installers
OutputBaseFilename=RemotePrint-Client-Setup-{#MyAppVersion}
; 程序是 win-x64 的自包含发布，安装程序也用 64 位的，只能装在 64 位 Windows 10 及以上
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
PrivilegesRequired=admin
; 升级时客户端多半在通知区域里运行：请用户关掉它，装完不替用户重新打开
CloseApplications=yes
CloseApplicationsFilter={#ClientExe}
RestartApplications=no
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
chinesesimplified.ClientShortcut=RemotePrint 客户端
chinesesimplified.OtherTasks=其它选项：
chinesesimplified.AutostartTask=登录时自动启动客户端(&A)
chinesesimplified.LaunchClient=启动 RemotePrint 客户端(&L)

[Tasks]
; 默认勾选：装客户端的电脑就是负责打印的那一台，不自启就不会领作业；不想要的在向导里取消勾选
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:OtherTasks}"

[Files]
; 发布产物里带着调试符号（.pdb），不装到现场去
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{cm:ClientShortcut}"; Filename: "{app}\{#ClientExe}"
; 登录自启的快捷方式带 --hidden：登录后客户端只在通知区域里出现，不弹设置窗口（配置还不完整时客户端自己会弹）。
; 放在运行安装程序的那个用户的「启动」文件夹里：只有他会自动启动，别的用户登录不受影响
Name: "{userstartup}\{cm:ClientShortcut}"; Filename: "{app}\{#ClientExe}"; Parameters: "--hidden"; Tasks: autostart

[Run]
; 安装程序是提权运行的；用最初启动它的那个普通用户身份打开客户端，否则客户端会以管理员身份运行
Filename: "{app}\{#ClientExe}"; Description: "{cm:LaunchClient}"; Flags: postinstall nowait skipifsilent runasoriginaluser

[Code]
// 覆盖安装只加不减：任务项这次没勾的时候，上一次放进「启动」文件夹的快捷方式不会自己消失，不删掉的话
// 取消勾选之后客户端照样自启
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep <> ssPostInstall) or WizardIsTaskSelected('autostart') then
    Exit;
  if DeleteFile(ExpandConstant('{userstartup}\{cm:ClientShortcut}.lnk')) then
    Log('任务项没有勾选：删掉上一次装的自启快捷方式');
end;
