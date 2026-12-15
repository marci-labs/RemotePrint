; 两个安装程序共用的定义。版本号和发布目录由 installer\build.ps1 传入，不在这里写死。
#define MyAppName "RemotePrint"
#define MyAppPublisher "RemotePrint Contributors"
#define MyAppURL "https://github.com/marci-labs/RemotePrint"

#ifndef MyAppVersion
  #error MyAppVersion 没有传入：用 installer\build.ps1 编译，或者 /DMyAppVersion=<版本>
#endif
#ifndef PublishDir
  #error PublishDir 没有传入：用 installer\build.ps1 编译，或者 /DPublishDir=<发布目录>
#endif
