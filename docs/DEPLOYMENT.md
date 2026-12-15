# RemotePrint 运行与部署

> 面向部署的人和现场实施的人：怎么把服务端和客户端跑起来、注册成服务、验证装对了没有、出了问题看哪里。
> 设计见 [DESIGN.md](DESIGN.md)，接口见其中第 5 章。

## 1. 需要准备什么

| 角色 | 装在哪 | 要求 |
|---|---|---|
| 服务端 | 局域网内一台常开的 Windows 电脑或服务器 | Windows 10 及以上；放行一个入站端口（默认 53980）；装好 LibreOffice（见 3.5） |
| 客户端 | 连着打印机的那台 Windows 电脑 | Windows 10 及以上；打印机的驱动已经装好 |

- 服务端不需要安装 Office：Word、Excel 文档的读取和排版都由 LibreOffice 完成。连着打印机的客户端电脑上，LibreOffice 和 Office 都不用装。
- 服务端和客户端的发布包都是自包含的，目标电脑不用安装 .NET。
- 两台电脑在同一个局域网里。客户端只主动连服务端，不开放入站端口。
- 客户端与服务端之间不要放会缓冲响应的反向代理：PDF 是随长轮询的响应直接送出的。
- 目前只在 Windows 10 上验证过。

## 2. 生成发布包

```
dotnet publish src/RemotePrint.Server -p:PublishProfile=win-x64 -o <输出目录>
dotnet publish src/RemotePrint.Client -p:PublishProfile=win-x64 -o <输出目录>
```

把各自的输出目录压成 zip 发到目标电脑。发布配置在各工程的 `Properties/PublishProfiles/win-x64.pubxml` 里。

| 包 | 内容 |
|---|---|
| 服务端 | `RemotePrint.Server.exe`（约 104 MB）和 `e_sqlite3.dll`，两者必须放在同一个目录 |
| 客户端 | 一个 `RemotePrint.Client.exe`（约 17 MB，已裁剪） |

## 3. 服务端

### 3.1 先在控制台里试运行

双击或在命令行里运行 `RemotePrint.Server.exe`，看到下面这行就是起来了：

```
RemotePrint 服务端已启动：监听 http://0.0.0.0:53980，数据目录 C:\ProgramData\RemotePrint。
```

在另一台电脑上打开 `http://<服务端地址>:53980/api/devices`，返回 `{"devices":[]}` 说明网络是通的。

### 3.2 注册成 Windows 服务

以管理员身份打开命令行：

```
sc.exe create RemotePrint.Server binPath= "C:\RemotePrint\RemotePrint.Server.exe" start= auto
sc.exe description RemotePrint.Server "RemotePrint 打印服务端"
sc.exe failure RemotePrint.Server reset= 86400 actions= restart/5000/restart/5000/restart/5000
net start RemotePrint.Server
```

- `binPath=` 后面的引号里是 exe 的完整路径；路径带空格时写成 `binPath= "\"C:\Program Files\RemotePrint\RemotePrint.Server.exe\""`。
- 要带参数就接在路径后面，例如 `binPath= "C:\RemotePrint\RemotePrint.Server.exe --data-dir D:\RemotePrint\data"`。
- 第三行让服务在异常退出后 5 秒自动重启。
- 服务以本地系统账号运行，数据目录默认是 `C:\ProgramData\RemotePrint`，不用额外授权。

放行入站端口：

```
netsh advfirewall firewall add rule name="RemotePrint" dir=in action=allow protocol=TCP localport=53980
```

卸载：`net stop RemotePrint.Server`，然后 `sc.exe delete RemotePrint.Server`。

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

服务端用 LibreOffice 把 Word、Excel 文档转成 PDF。它是服务端的前置条件，单独安装；服务端不需要安装 Office，客户端电脑上两者都不用装。

- **版本**：验证过的版本是 LibreOffice 26.8.3.1，部署时固定用这个版本。
- **安装位置**：默认在标准安装位置找，Windows 上是 `%ProgramFiles%\LibreOffice\program\soffice.com`，没有再找 `%ProgramFiles(x86)%` 下的同一位置。装在别处时用 `--libreoffice` 给出主程序的完整路径，例如 `--libreoffice "D:\LibreOffice\program\soffice.com"`。给的是 `soffice.exe` 时，自动改用同目录下的 `soffice.com`。
- **找不到时**：服务端照常启动，日志里有一行错误。提交 PDF 不受影响；提交 Word、Excel 返回 422 `CONVERSION_FAILED`，原因里写了找过的路径。装好之后不用重启服务，下一次提交就会用上。
- **字体**：LibreOffice 用服务端上已安装的字体排版。业务模板用到了系统里没有的字体时，要先装到服务端上，否则会被替换成别的字体，版式可能走样。
- **并发**：同时进行的转换数默认取 CPU 逻辑核心数的一半（最少 2、最多 5），启动日志里写着实际生效的个数。每个进行中的转换峰值约 240 到 325 MB 内存；服务每次启动之后会在后台预热几秒，不影响受理作业。

## 4. 客户端

1. 把 `RemotePrint.Client.exe` 放到一个固定目录，双击运行，出现设置窗口。
2. 填服务端地址，例如 `http://192.168.1.10:53980`（不写协议时按 http 处理）。
3. 填显示名称（留空就用设备 ID），在列表里选打印机。
4. 点「测试打印」：不经过服务端，直接在这台电脑的打印机上出一张测试页。确认打印机选对了、中文和灰度正常。
5. 点「保存」。窗口顶部的状态行变成「● 已连接」就说明客户端已经连上服务端。

以后改配置还是在同一个窗口里改，保存后立刻按新设置重连。

![客户端的设置窗口](images/client-settings.png)

- **关闭窗口就是退出客户端。** 需要它一直在后台运行时，不要关这个窗口；托盘和开机自启的形态另行安排。
- **设备 ID 取自电脑名**，第一次运行时写进配置文件，之后不变。局域网里两台电脑的电脑名相同时，先改其中一台的 `client.json` 里的 `deviceId` 再启动，否则两台会互相领走对方的作业。
- 一台电脑同一时间只运行一个客户端。

| 位置 | 内容 |
|---|---|
| `%LocalAppData%\RemotePrint\client.json` | 配置：设备 ID、服务端地址、显示名称、打印机名称、渲染分辨率（`dpi`，默认 300） |
| `%LocalAppData%\RemotePrint\logs\client-yyyyMMdd.log` | 客户端日志，保留 14 天 |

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
| 提交返回 503 `DEVICE_OFFLINE` | 目标设备 5 秒内没有来领作业：客户端没连上、设备 ID 写错了，或者它正在打印上一个作业。看客户端的状态行和设备列表 |
| 提交返回 400 `VALIDATION` | 响应里的 `message` 写了哪个参数不对；请求体必须是 PDF、docx 或 xlsx 文件的内容本身，其它格式（包括旧格式的 doc、xls）不收 |
| 提交返回 422 `CONVERSION_FAILED` | 文档转换没有成功，`message` 是原因，`jobId` 可以拿去查询作业。找不到 LibreOffice：看启动日志，检查有没有装、位置对不对（3.5）；排队超时：同时提交的文档太多或者机器太慢，调大 `--max-conversions` 或 `--conversion-queue`；转换超时：调大 `--conversion-timeout`；LibreOffice 没有生成 PDF：文档多半是坏的，拿它在服务端上手工转一次确认 |
| 业务系统没有收到回调 | 按作业查回调情况（第 7 章）：`Pending` 是还在重试，等到 `nextAttemptAt` 再看；`Dead` 是重试完了，`lastError` 是原因，服务端日志里也有。常见的原因：业务系统的地址从服务端这台电脑访问不到、返回的不是 2xx、处理太久超过了 `--callback-timeout` |
| 打出来的 Word / Excel 版式不对，或者有乱码 | 业务模板用到的字体没有装在服务端上（见 3.5）；表格的列宽不够时内容会被拆行 |
| 作业是 `Failed` | `error` 里是原因。常见的有「找不到打印机」（打印机被改名或删除，在客户端里重新选一台并保存）、PDF 打不开，以及文档转换失败（见「提交返回 422」那一行） |
| 作业是 `Expired` | 设备收到作业时已经过了有效期，通常是上一个作业还没打印完；也可能是设备回报的结果没有送到。作业不会补打，需要的话用新的请求 ID 重新提交 |
| 客户端状态行是「连不上服务端」 | 服务端在不在运行；地址和端口对不对；防火墙有没有放行 |
| 测试打印成功了但没出纸 | 打开打印机的队列窗口看有没有卡住的作业：打印机脱机、缺纸、暂停了 |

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
