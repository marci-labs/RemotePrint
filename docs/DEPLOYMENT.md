# RemotePrint 运行与部署

> 面向部署的人和现场实施的人：怎么装服务端和客户端、验证装对了没有、出了问题看哪里。
> 设计见 [DESIGN.md](DESIGN.md)，接口见其中第 5 章。

## 1. 需要准备什么

| 角色 | 装在哪 | 要求 |
|---|---|---|
| 服务端 | 局域网内一台常开的 Windows 电脑或服务器 | 64 位的 Windows 10 及以上；安装时要管理员权限；放行一个入站端口（默认 53980，安装程序可以代劳） |
| 客户端 | 连着打印机的那台 Windows 电脑 | 64 位的 Windows 10 及以上；安装时要管理员权限；打印机的驱动已经装好 |

- 三个安装包：服务端的完整包 `RemotePrint-Server-Setup-Full-<版本>.exe`（约 393 MB，里面带着 LibreOffice 的官方安装包）、服务端的升级包 `RemotePrint-Server-Setup-<版本>.exe`（约 34 MB，不带 LibreOffice）、客户端 `RemotePrint-Client-Setup-<版本>.exe`（约 8 MB）。安装包都是自包含的，目标电脑不用安装 .NET，服务端也不用联网。服务端第一次安装用完整包，之后升级用升级包；只处理 PDF 的现场用升级包也可以（见 3.1）。
- 服务端不需要安装 Office：Word、Excel 文档的读取和排版都由 LibreOffice 完成，完整包会把它一并装上（见 3.5）。连着打印机的客户端电脑上，LibreOffice 和 Office 都不用装。
- 安装包没有数字签名。从网上下载后第一次运行，Windows 可能提示「Windows 已保护你的电脑」：点「更多信息」，再点「仍要运行」；接着会提示「未知发布者」，确认是 RemotePrint 的安装包后继续。
- 两台电脑在同一个局域网里。客户端只主动连服务端，不开放入站端口。
- 客户端与服务端之间不要放会缓冲响应的反向代理：PDF 是随长轮询的响应直接送出的。
- 目前只在 Windows 10 上验证过。

## 2. 安装包

### 2.1 生成

在仓库根目录运行：

```
installer\build.ps1
```

它会发布服务端和客户端，然后编译安装脚本：客户端编一次，服务端编两次（升级包和完整包）。编完整包之前会确认 LibreOffice 的官方安装包在本地齐全可用。产物在 `artifacts\installers\` 下。

| 要准备的东西 | 说明 |
|---|---|
| .NET SDK | 和构建仓库的要求相同 |
| Inno Setup 7 | 安装包的编译工具。`winget install --id JRSoftware.InnoSetup.7 -e --silent`，或者到 <https://jrsoftware.org/isdl.php> 下载安装。装在别的位置时用 `-IsccPath` 指出 `ISCC.exe` 在哪里 |
| LibreOffice 26.8.3 的官方安装包 | 只在生成完整包时需要。第一次运行时会从官方站点下载（376 MB）到 `%LOCALAPPDATA%\RemotePrint\tools\download\`，之后复用。脚本会核对它的 SHA-256 和固定值一致，不一致就停下来。网络不方便时用 `-LibreOfficeMsi` 指定已经下载好的那一份 |

- 版本号只有一个来源：根目录 `Directory.Build.props` 里的 `<Version>`。程序的文件属性、安装包的文件名和文件属性都取它。
- CI 每次运行（push master、PR、手动触发）也会生成这三个安装包，在该次运行页面的 Artifacts 里（`installers`，保留 14 天）。生成之后由 `installer\verify.ps1` 核对：三个包都在、文件名和文件属性里的版本号是对的、大小处在各自的量级。发版前也可以手动运行它。
- 只要客户端和服务端的升级包时加 `-SkipFull`：不生成完整包，也就不需要 LibreOffice 的官方安装包。
- 只改了安装脚本、想省掉发布这一步时，加 `-SkipPublish`。这时发布目录里必须是同一个版本的程序，否则构建会停下来。
- 安装脚本在 `installer\` 下：`RemotePrint.Server.iss`（两个服务端包共用）、`RemotePrint.Client.iss`，两个共用的定义在 `Common.iss`。

### 2.2 静默安装和静默卸载

给自动化部署和验收用。三个安装包的用法相同，下面用服务端举例。

```
RemotePrint-Server-Setup-<版本>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=C:\Temp\server-install.log
"C:\Program Files\RemotePrint\Server\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=C:\Temp\server-uninstall.log
```

| 参数 | 含义 |
|---|---|
| `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` | 不显示任何界面和对话框，不重启。静默安装仍然需要管理员权限：在一个已经提权的命令行里运行，或者用能提权的方式下发（比如组策略、远程运维工具） |
| `/LOG=<文件>` | 把安装过程的详细日志写到这个文件，排查问题时用 |
| `/DIR="<目录>"` | 换一个安装目录。默认是 `C:\Program Files\RemotePrint\Server`（客户端是 `…\RemotePrint\Client`） |
| `/TASKS="firewall"` | 只选指定的任务项。服务端的任务项是 `firewall`（放行入站端口 53980），客户端是 `autostart`（登录时自动启动） |
| `/MERGETASKS="!firewall"` | 在默认选择的基础上增减：`!` 开头表示取消勾选。服务端默认勾选 `firewall`，客户端默认勾选 `autostart`；不要自启就用 `/MERGETASKS="!autostart"`，之前装上去的自启快捷方式会一并删掉。升级和覆盖安装沿用上一次的选择 |
| `/DELETEDATA=1` | 只用于卸载服务端：连数据目录 `%ProgramData%\RemotePrint` 一起删掉，不出现「保留数据目录」的小窗。不给时，静默卸载保留数据目录 |

安装包的退出码：`0` 成功；`10` 文件已经装好，但安装完成后的某一步没有做成（完整包里 LibreOffice 没装上、Windows 服务没有注册或没有启动、入站规则没有加上），原因在日志里；`11` 只会出现在升级包上：装好了、服务在运行，但这台电脑上没有 LibreOffice，服务端只能处理 PDF（见 3.1）；其它值见 Inno Setup 的说明（`1` 初始化失败，`2` 在安装开始之前取消，`5` 在安装过程中取消，客户端的安装包在用户的会话以外静默运行、关不掉正在运行的客户端时也是这个值（见第 4 章「升级」）；`7` 升级包的向导提示没有找到 LibreOffice 时选了「否」：向导随即结束，什么都没有装）。

卸载程序先把自己复制到临时目录，再从那里执行：命令在复制完成时就返回（不到一秒），卸载在后台继续，程序目录最后由它自己删掉。脚本里要等它结束的话，等安装目录下的 `unins000.exe` 消失再继续。Inno Setup 旧版本文档里的 `_?=<安装目录>` 参数（原地运行、等卸载结束）对这批安装包不起作用：带上它时卸载程序照样复制自己、照样立即返回。从命令行启动界面卸载（不带 `/SILENT`、`/VERYSILENT`）也是这样：在小窗里点了「卸载」之后，最先启动的进程随即返回，退出码不是 `0`，这不代表卸载失败，卸载在后台继续。

## 3. 服务端

### 3.1 用安装包安装

服务端第一次安装用完整包 `RemotePrint-Server-Setup-Full-<版本>.exe`，之后升级用升级包 `RemotePrint-Server-Setup-<版本>.exe`（见 3.2）。两个包装出来的是同一个程序，区别只在带不带 LibreOffice。

双击完整包，按向导走：

1. 「选择目标位置」：安装目录，默认 `C:\Program Files\RemotePrint\Server`。向导没有欢迎页，打开就是这一页。
2. 「选择附加任务」：**放行入站端口 53980（TCP）**，默认勾选。不勾的话服务端照常运行，但其它电脑连不上它，要照 3.6 的办法自己加规则。
3. 「准备安装」：点「安装」之后、开始复制文件之前，安装程序会看一眼机器上的 LibreOffice。这一步不提问，直接继续：
   - 已经是 **26.8.3**：不动它。
   - 没装：静默安装随包的 LibreOffice 26.8.3（一两分钟，不建桌面快捷方式、不抢 Word 和 Excel 文件的关联、不联网检查更新）。
   - 装的是**别的版本**：不动它，服务端会用它来转换 Word 和 Excel 文档。版本不同时转换结果可能略有差别，安装日志里有一行写明。要换成验证过的版本，先卸载现有的 LibreOffice，再运行一次完整包。
4. 「正在安装」：复制文件，必要时装 LibreOffice，注册 Windows 服务 `RemotePrint.Server`（自动启动），启动它，按任务项加入站规则。
5. 最后一页只有「完成」一个按钮。装完服务已经在运行，不用重启电脑。

从 zip 包的手工部署换到安装包：服务会重新注册到新的安装目录。以前用 `sc.exe` 在 `binPath` 后面带过的参数（比如 `--data-dir`）会原样保留；旧目录里的文件不会被碰，确认新位置能正常工作之后可以自己删。

升级包的向导和完整包一样，只是不装 LibreOffice。点「安装」之后、开始复制文件之前，它会看一眼这台电脑：

- 已经装有 LibreOffice，或者已经装过 RemotePrint 服务端：照常安装。LibreOffice 不动，版本和验证过的不同时只写进日志。
- 两者都没有：提示「没有找到 LibreOffice」，说明装完之后服务端只能处理 PDF。选「是」照常安装；选「否」时向导随即结束，不再有别的提问，什么都没有装，退出码是 `7`（安装日志里写着「没有继续安装」）。静默安装时没有这个提示，照常安装，结束时退出码是 `11`。

只处理 PDF 的现场用升级包就够了。之后要处理 Word 和 Excel，用完整包重新运行一次，或者单独安装 LibreOffice；装好之后不用重启服务，下一次提交就会用上。

### 3.2 升级与卸载

**升级**用升级包：在新旧版本上直接运行新版本的 `RemotePrint-Server-Setup-<版本>.exe`（也可以静默安装），安装程序先停服务、换文件，再重新注册并启动服务。用完整包升级效果相同，只是要多下载约 360 MB。上一次安装时选过的任务项会被记住。数据目录 `%ProgramData%\RemotePrint` 不受影响。

**卸载**：在「设置 → 应用」里卸载「RemotePrint 服务端」，或者运行安装目录下的 `unins000.exe`。机器上有数据目录时，先出现一个小窗：写明数据目录的位置和里面有什么，下面是一个**默认不勾选**的「保留数据目录」复选框。

- 直接点「卸载」：连 `%ProgramData%\RemotePrint` 一起删掉，作业记录和设备登记就找不回来了（客户端下次连上会重新登记）。
- 勾上「保留数据目录」再点「卸载」：数据目录留着。
- 点「取消」：什么都不动。

点「卸载」之后只剩进度窗口，没有别的提问，也不再提示「已顺利移除」。卸载程序会停止并删除服务、移除安装程序加的入站规则、删除程序文件。机器上没有数据目录时不出这个小窗，只有安装程序自带的确认框和完成提示。LibreOffice 是独立的产品，不会被卸载。静默卸载不出现这个小窗：默认保留数据目录，要删就带 `/DELETEDATA=1`（见 2.2）。

之前手工加过的、也叫 `RemotePrint` 的入站规则：安装程序勾选任务项时会先删掉同名的再加一条；卸载时只移除安装程序自己加的。

### 3.3 参数

全部是命令行参数，写在服务的 `binPath` 里或控制台命令后面。

| 参数 | 默认值 | 含义 |
|---|---|---|
| `--urls` | `http://0.0.0.0:53980` | 监听地址，多个用分号隔开 |
| `--data-dir` | `%ProgramData%\RemotePrint` | 数据库、日志和文档转换用的目录 |
| `--max-copies` | `100` | 一份作业最多的份数 |
| `--max-body-bytes` | `20971520` | 请求体上限，字节；超过返回 413 |
| `--validity` | `00:01:00` | 作业的默认有效期（最长 5 分钟） |
| `--device-wait` | `00:00:05` | 没有设备来领作业时，提交最多等多久 |
| `--transfer-idle` | `00:00:30` | 送 PDF 期间允许连续没有进展的时间 |
| `--grace` | `00:00:30` | 有效期过后留给设备回报结果的时间 |
| `--poll-timeout` | `00:00:30` | 一次长轮询最多挂多久 |
| `--online-window` | `00:00:35` | 设备来领过作业之后，多久之内算在线；不能小于 `--poll-timeout` |
| `--libreoffice` | 标准安装位置（见 3.5） | LibreOffice 主程序 `soffice` 的位置 |
| `--max-conversions` | CPU 逻辑核心数的一半，最少 2、最多 5 | 同时进行的文档转换数，也是 LibreOffice 配置目录的个数；可以填 1 到 32 |
| `--conversion-queue` | `00:00:30` | 同时进行的转换已经占满时，提交最多排多久；排不上返回 422 |
| `--conversion-timeout` | `00:01:00` | 一次文档转换最长多久，到时间结束 LibreOffice 的进程 |
| `--callback-timeout` | `00:00:10` | 单次回调从发出到收到响应最多等多久，超时算这次投递失败 |
| `--job-retention` | `7.00:00:00` | 作业记录和它的回调投递记录保留多久，到期由后台清理（1 到 3650 天） |

时间一律写成 `时:分:秒`，带天数的写成 `天.时:分:秒`（`7.00:00:00` 是 7 天）。参数不合法时服务起不来，原因写在控制台和日志里。

### 3.4 数据与日志

| 位置 | 内容 |
|---|---|
| `<数据目录>\remoteprint.db` | 设备登记、作业记录（含每个请求 ID 对应的响应）和回调投递记录 |
| `<数据目录>\libreoffice\profile-1` … | LibreOffice 的配置目录，每个转换并发一个，长期保留；服务启动时补建缺少的 |
| `<数据目录>\libreoffice\work` | 转换的工作目录：输入、输出和临时文件，用完即删；服务启动时清空 |
| `<数据目录>\logs\server-yyyyMMdd.log` | 服务端日志，按本机日期一天一个，保留 14 天 |

日志里每个请求一行（方法、路径、状态码、耗时），作业的受理和结束各一行。文档转换每次一行（等待时间、转换时间、用的是哪个配置目录），失败一次一行错误；服务启动时有一行写出 LibreOffice 的位置和实际生效的并发个数，预热每个配置目录各一行。回调每次投递一行，成功和失败都记，失败带原因；进死信时记一条错误。时间都是本机时间。作业记录和回调投递记录默认保留 7 天（`--job-retention`），后台每天清理一次过期的。

### 3.5 LibreOffice 与字体

服务端用 LibreOffice 把 Word、Excel 文档转成 PDF。用安装包装服务端时它会一并装上（见 3.1）；用 zip 包手工部署时要自己先装好。服务端不需要安装 Office，客户端电脑上两者都不用装。

- **版本**：验证过的版本是 LibreOffice 26.8.3.1，完整包里带的也是它。LibreOffice 是 Mozilla Public License 2.0 许可的自由软件，许可以及源码的获取方式见仓库根目录的 `THIRD-PARTY-NOTICES.md`，服务端的安装目录里也放了一份。
- **安装位置**：默认在标准安装位置找，Windows 上是 `%ProgramFiles%\LibreOffice\program\soffice.com`，没有再找 `%ProgramFiles(x86)%` 下的同一位置。装在别处时用 `--libreoffice` 给出主程序的完整路径，例如 `--libreoffice "D:\LibreOffice\program\soffice.com"`。给的是 `soffice.exe` 时，自动改用同目录下的 `soffice.com`。
- **找不到时**：服务端照常启动，日志里有一行错误。提交 PDF 不受影响；提交 Word、Excel 返回 422 `CONVERSION_FAILED`，原因里写了找过的路径。装好之后不用重启服务，下一次提交就会用上。
- **字体**：LibreOffice 用服务端上已安装的字体排版。业务模板用到了系统里没有的字体时，要先装到服务端上，否则会被替换成别的字体，版式可能走样。
- **并发**：同时进行的转换数默认取 CPU 逻辑核心数的一半（最少 2、最多 5），启动日志里写着实际生效的个数。每个进行中的转换峰值约 240 到 325 MB 内存；服务每次启动之后会在后台预热几秒，不影响受理作业。

### 3.6 手工放行入站端口

安装时没有勾选「放行入站端口 53980（TCP）」，或者用的是 zip 包手工部署时，以管理员身份运行：

```
netsh advfirewall firewall add rule name="RemotePrint" dir=in action=allow protocol=TCP localport=53980
```

用 `netsh advfirewall firewall show rule name="RemotePrint"` 能看到这条规则就说明加上了。换过端口（`--urls`）的话规则里的端口也要跟着换。删掉它：`netsh advfirewall firewall delete rule name="RemotePrint"`。

## 4. 客户端

### 用安装包安装

双击 `RemotePrint-Client-Setup-<版本>.exe`，按向导走。默认装到 `C:\Program Files\RemotePrint\Client`。

- **「选择附加任务」里的「登录时自动启动客户端」默认勾选**，不想要就取消勾选；以后升级时取消勾选也一样，上一次放进去的自启快捷方式会被删掉。勾选时，快捷方式会放进**运行安装程序的那个用户**的「启动」文件夹：只有这个用户登录时客户端会自动启动。自启的快捷方式带 `--hidden` 参数：登录后客户端只在通知区域（托盘）里出现，不弹设置窗口；配置还不完整（还没填服务端地址或打印机）时设置窗口会打开。别的用户登录不受影响。这一点只对「谁安装、谁使用」的情况成立：如果安装时用的是别人的管理员账号，快捷方式会进到那个账号的启动文件夹里，这时请取消勾选，装好后在需要的位置自己放一个快捷方式。
- 最后一页的「启动 RemotePrint 客户端」默认勾选，点「完成」后直接打开设置窗口；不想马上打开就先取消勾选。
- 开始菜单的「RemotePrint」组里有「RemotePrint 客户端」和「卸载 RemotePrint 客户端」。
- **升级**：直接运行新版本的安装包。客户端正在运行时（多半缩在托盘里），安装程序会先把它关掉，再换文件。在用户的会话里运行都是这样，双击向导和静默运行一样。**在用户的会话以外静默运行**（例如用远程管理工具在后台运行安装程序）时，安装程序关不掉另一个会话里的客户端，程序文件被占用，它会放弃：以退出码 5 结束，什么都没有改动，客户端照常运行。要远程静默升级，先让客户端退出（托盘菜单的「退出」），或者改成在用户的会话里运行。
- **卸载**：开始菜单里的「卸载 RemotePrint 客户端」，或者「设置 → 应用」。配置和日志（`%LocalAppData%\RemotePrint`）会保留，想清干净就自己删掉这个目录。

装好之后从开始菜单打开「RemotePrint 客户端」，出现设置窗口：

1. 填服务端地址，例如 `http://192.168.1.10:53980`（不写协议时按 http 处理）。
2. 填显示名称（留空就用设备 ID），在列表里选打印机。
3. 点「测试打印」：不经过服务端，直接在这台电脑的打印机上出一张测试页。确认打印机选对了、中文和灰度正常。
4. 点「保存」。窗口顶部的状态行变成「● 已连接」就说明客户端已经连上服务端。

以后改配置还是在同一个窗口里改，保存后立刻按新设置重连。

![客户端的设置窗口](images/client-settings.png)

- **关掉设置窗口不退出客户端**：窗口只是收进通知区域，客户端接着运行；没保存的修改会丢掉。要退出，用托盘菜单里的「退出」，见下一节。
- **设备 ID 取自电脑名**，第一次运行时写进配置文件，之后不变。局域网里两台电脑的电脑名相同时，先改其中一台的 `client.json` 里的 `deviceId` 再启动，否则两台会互相领走对方的作业。
- 一台电脑同一时间只运行一个客户端。

| 位置 | 内容 |
|---|---|
| `%LocalAppData%\RemotePrint\client.json` | 配置：设备 ID、服务端地址、显示名称、打印机名称、渲染分辨率（`dpi`，默认 300） |
| `%LocalAppData%\RemotePrint\logs\client-yyyyMMdd.log` | 客户端日志，保留 14 天。启动和退出各一行；托盘图标在「已连接」和「未连接」之间切换时各一行 |

### 通知区域（托盘）

客户端启动之后一直在后台运行，任务栏右下角的通知区域里有它的图标。

- **图标说明状态**：绿点是已连接，红点是未连接（正在连接、连不上服务端、还没有配置）。鼠标停在图标上能看到具体的状态，和设置窗口顶部的状态行相同。
- **打开设置**：左键点击图标，或者右键 → 「打开设置」。客户端已经在运行时从开始菜单再打开它，不会开第二个，也是打开它的设置窗口。
- **退出**：右键 → 「退出」。客户端结束，图标随之消失，这台设备就不再领作业。正在打印的时候没有额外的确认。
- **没有气泡通知**：连接断开、恢复、打印完成都不会弹提示，状态只看图标。
- **图标默认在折叠区里**：任务栏右下角的「^」里面。想让它一直显示在任务栏上：设置 → 个性化 → 任务栏 → 「选择哪些图标显示在任务栏上」，把「RemotePrint 客户端」打开。

### 无界面运行

给自动化验证和不方便开窗口的场合用：

```
RemotePrint.Client.exe --config <配置文件> --no-window [--print-to-file <文件>] [--exit-after <秒>]
```

| 参数 | 含义 |
|---|---|
| `--config` | 配置文件的路径，不给就用默认位置 |
| `--no-window` | 不显示窗口，一直运行到被结束，或者到 `--exit-after` 指定的时间 |
| `--print-to-file` | 不交给打印机，静默写到这个文件。只有支持后台指定输出文件的打印驱动才行，Windows 自带的「Microsoft Print to PDF」可以 |
| `--exit-after` | 运行多少秒之后退出 |

登录自启用的是另一个参数：`RemotePrint.Client.exe --hidden`，启动后不显示设置窗口，只在通知区域里运行，见上面「通知区域」。它和 `--no-window` 不能同时用。参数缺值、不是数字或者不认识时，客户端弹出一个用法提示，以退出码 2 结束。

## 5. 确认整条链路通了

1. 服务端和客户端按上面的步骤跑起来，客户端状态行是「已连接」。
2. 查设备列表：`GET http://<服务端地址>:53980/api/devices`，里面应该有这台设备。
3. 提交一份文档，PDF、Word（docx）、Excel（xlsx）都可以，文件内容直接放在请求体里，不需要文件名（把尖括号里的内容换成实际值）：

   ```
   curl -X POST --data-binary @单据.docx "http://<服务端地址>:53980/api/jobs?deviceId=<设备 ID>&requestId=试打-1&copies=1"
   ```

4. 返回 202 和一段 JSON，里面有 `jobId`；打印机出纸。Word、Excel 文档先由服务端转成 PDF，提交比直接给 PDF 多等 2–3 秒（新装好之后的第一次更久）。
5. 查询结果：`GET http://<服务端地址>:53980/api/jobs/<jobId>`，`state` 是 `Completed`。提交时带上 `callbackUrl` 的话，作业结束后服务端会主动通知，见第 7 章。

提交返回 422 `CONVERSION_FAILED` 说明文档转换没有成功，响应里的 `message` 是原因，见下一章。

## 6. 出问题时

| 现象 | 先看什么 |
|---|---|
| 运行安装包时提示「Windows 已保护你的电脑」或「未知发布者」 | 安装包没有数字签名。确认文件来自 RemotePrint 的正式发布，再点「更多信息 → 仍要运行」 |
| 安装服务端时装到一半停了，或者静默安装的退出码是 10 | 带 `/LOG=<文件>` 再运行一次，看日志最后几行。常见的是 LibreOffice 没装上（`msiexec` 的退出码在日志里，多半是这台电脑上有另一个安装正在进行）、服务没有注册或没有启动（到「服务」里看 `RemotePrint.Server`，或者看 `%ProgramData%\RemotePrint\logs`） |
| 运行升级包时提示没有找到 LibreOffice，或者静默安装的退出码是 11 | 这台电脑上没有 LibreOffice。提示里选「否」时安装程序直接退出，什么都没有装（退出码 7）；选「是」或者静默安装时装好了，但服务端现在只能处理 PDF，Word 和 Excel 要等装好 LibreOffice 才行。用完整包 `RemotePrint-Server-Setup-Full-<版本>.exe` 重新运行一次，或者单独安装 LibreOffice（装好之后不用重启服务） |
| 机器上已经有别的版本的 LibreOffice | 安装程序不会动它，服务端用的是现有的那一份（装在标准位置时）。转换结果和验证过的版本可能略有差别；要换成 26.8.3，先卸载现有的，再运行一次完整包（会重新安装 LibreOffice） |
| 装完之后别的电脑连不上服务端 | 入站端口放行了没有：`netsh advfirewall firewall show rule name="RemotePrint"`。没有就按 3.6 手工加，或者重新运行安装包并勾上那项 |
| 想让服务带参数（比如换数据目录） | 安装之后用 `sc.exe config RemotePrint.Server binPath= "\"C:\Program Files\RemotePrint\Server\RemotePrint.Server.exe\" --data-dir D:\RemotePrint\data"` 改。以后升级时安装程序会把这些参数原样带过去 |
| 提交返回 503 `DEVICE_OFFLINE` | 目标设备 5 秒内没有来领作业：客户端没连上、设备 ID 写错了，或者它正在打印上一个作业。看客户端的状态行和设备列表 |
| 提交返回 400 `VALIDATION` | 响应里的 `message` 写了哪个参数不对；请求体必须是 PDF、docx 或 xlsx 文件的内容本身，其它格式（包括旧格式的 doc、xls）不收 |
| 提交返回 422 `CONVERSION_FAILED` | 文档转换没有成功，`message` 是原因，`jobId` 可以拿去查询作业。找不到 LibreOffice：看启动日志，检查有没有装、位置对不对（3.5）；排队超时：同时提交的文档太多或者机器太慢，调大 `--max-conversions` 或 `--conversion-queue`；转换超时：调大 `--conversion-timeout`；LibreOffice 没有生成 PDF：文档多半是坏的，拿它在服务端上手工转一次确认 |
| 业务系统没有收到回调 | 按作业查回调情况（第 7 章）：`Pending` 是还在重试，等到 `nextAttemptAt` 再看；`Dead` 是重试完了，`lastError` 是原因，服务端日志里也有。常见的原因：业务系统的地址从服务端这台电脑访问不到、返回的不是 2xx、处理太久超过了 `--callback-timeout` |
| 打出来的 Word / Excel 版式不对，或者有乱码 | 业务模板用到的字体没有装在服务端上（见 3.5）；表格的列宽不够时内容会被拆行 |
| 作业是 `Failed` | `error` 里是原因。常见的有「找不到打印机」（打印机被改名或删除，在客户端里重新选一台并保存）、PDF 打不开，以及文档转换失败（见「提交返回 422」那一行） |
| 作业是 `Expired` | 设备收到作业时已经过了有效期，通常是上一个作业还没打印完；也可能是设备回报的结果没有送到。作业不会补打，需要的话用新的请求 ID 重新提交 |
| 客户端状态行是「连不上服务端」，或者托盘图标是红点 | 服务端在不在运行；地址和端口对不对；防火墙有没有放行。鼠标停在托盘图标上能看到具体原因 |
| 测试打印成功了但没出纸 | 打开打印机的队列窗口看有没有卡住的作业：打印机脱机、缺纸、暂停了 |
| 托盘里找不到客户端的图标 | 图标默认在折叠区（「^」）里，见第 4 章「通知区域」。还是找不到：客户端在不在运行（任务管理器里找 RemotePrint.Client），客户端日志里有没有「通知区域里加不上图标」 |
| 静默运行客户端的安装包，退出码是 5，客户端还在运行 | 安装程序是在用户的会话以外运行的：它关不掉另一个会话里的客户端，程序文件被占用，于是放弃，什么都没有改动（安装日志里有 `Session Mismatch`）。在用户的会话里运行，或者先让客户端退出，见第 4 章「升级」 |

两端都有日志，时间都是本机时间，可以直接对着看：服务端 `<数据目录>\logs`，客户端 `%LocalAppData%\RemotePrint\logs`。

## 7. 业务系统接回调

提交时在查询参数里带上 `callbackUrl`，作业结束后服务端会主动把结果 POST 到这个地址，不用按 jobId 轮询：

```
curl -X POST --data-binary @单据.docx "http://<服务端地址>:53980/api/jobs?deviceId=<设备 ID>&requestId=单号-1&callbackUrl=http%3A%2F%2F<业务系统地址>%3A8080%2Fprint%2Fdone"
```

回调地址是 http 或 https 的完整地址，特殊字符要转义，并且要能从服务端这台电脑访问到。

服务端发来的是一次 POST，`Content-Type` 是 `application/json`，请求体是这个作业的信息，和查询接口 `GET /api/jobs/<jobId>` 的返回是同一个结构：

```json
{"jobId":"…","requestId":"单号-1","deviceId":"PC1","state":"Completed","copies":1,"createdAt":"…","expiresAt":"…","finishedAt":"…","error":null}
```

`state` 是 `Completed`、`Failed` 或 `Expired`；失败和过期时 `error` 是原因。

接收方要做到三件事：

- **尽快返回 2xx。** 在 `--callback-timeout`（默认 10 秒）内返回 2xx 算投递成功；其它状态码、超时、连不上都算这次失败，服务端会重试：隔 30 秒、1 分钟、2 分钟、4 分钟各再试一次，一共最多 5 次。处理结果费时间的话，先记下来就返回，放到后台慢慢做。
- **按 `jobId` 去重。** 接收方处理了、但响应没送回服务端时，同一个作业的回调会再来一次。
- **不要依赖提交已经返回。** 回调可能比提交接口的响应先到，比如文档转换失败的作业。

没投成的回调可以查：

- `GET http://<服务端地址>:53980/api/jobs/<jobId>/callback`：这个作业的回调情况。`state` 是 `Pending`（还会重试）、`Delivered`（已投）或 `Dead`（重试完都没成功，不再重试）；`attempts` 是已经投的次数，`lastError` 是上一次失败的原因，`nextAttemptAt` 是下一次尝试的时间。提交时没有给回调地址的作业返回 404。
- `GET http://<服务端地址>:53980/api/callbacks?state=Dead`：列出死信，最近更新的在前，最多 100 条。`state=Pending` 列出还在重试的。

死信不会自动重投，也没有重投的接口。业务系统停机太久漏掉的回调，按自己记下的 jobId 调用查询接口就能拿到结果。

作业记录默认保留 7 天（`--job-retention`），清理之后作业和回调情况都查不到了。

## 附录 A. 备用：zip 包手工部署

不方便用安装包时（比如没有管理员权限、或者要在安装包里做改动之前先试一试），可以用 zip 包手工部署。步骤多，而且下面这些要自己做：装 LibreOffice、注册服务、放行端口、建快捷方式。

生成发布包：

```
dotnet publish src/RemotePrint.Server -p:PublishProfile=win-x64 -o <输出目录>
dotnet publish src/RemotePrint.Client -p:PublishProfile=win-x64 -o <输出目录>
```

把各自的输出目录压成 zip 发到目标电脑。发布配置在各工程的 `Properties/PublishProfiles/win-x64.pubxml` 里。

| 包 | 内容 |
|---|---|
| 服务端 | `RemotePrint.Server.exe`（约 104 MB）和 `e_sqlite3.dll`，两者必须放在同一个目录 |
| 客户端 | 一个 `RemotePrint.Client.exe`（已裁剪） |

**服务端**：先装好 LibreOffice（3.5），解压到一个固定目录。可以先在控制台里试运行 `RemotePrint.Server.exe`，看到下面这行就是起来了：

```
RemotePrint 服务端已启动：监听 http://0.0.0.0:53980，数据目录 C:\ProgramData\RemotePrint。
```

在另一台电脑上打开 `http://<服务端地址>:53980/api/devices`，返回 `{"devices":[]}` 说明网络是通的。然后以管理员身份打开命令行，注册成 Windows 服务并放行端口：

```
sc.exe create RemotePrint.Server binPath= "C:\RemotePrint\RemotePrint.Server.exe" start= auto
sc.exe description RemotePrint.Server "RemotePrint 打印服务端"
sc.exe failure RemotePrint.Server reset= 86400 actions= restart/5000/restart/5000/restart/5000
net start RemotePrint.Server
netsh advfirewall firewall add rule name="RemotePrint" dir=in action=allow protocol=TCP localport=53980
```

- `binPath=` 后面的引号里是 exe 的完整路径；路径带空格时写成 `binPath= "\"C:\Program Files\RemotePrint\RemotePrint.Server.exe\""`。
- 要带参数就接在路径后面，例如 `binPath= "C:\RemotePrint\RemotePrint.Server.exe --data-dir D:\RemotePrint\data"`。
- 第三行让服务在异常退出后 5 秒自动重启。
- 服务以本地系统账号运行，数据目录默认是 `C:\ProgramData\RemotePrint`，不用额外授权。

卸载：`net stop RemotePrint.Server`，`sc.exe delete RemotePrint.Server`，`netsh advfirewall firewall delete rule name="RemotePrint"`，再删掉程序目录。

**客户端**：解压到一个固定目录，双击 `RemotePrint.Client.exe`，出现设置窗口，按第 4 章的步骤填。要开机自启，自己在「启动」文件夹里放一个快捷方式；不想登录后弹出窗口，给这个快捷方式加 `--hidden` 参数。
