# RemotePrint 运行与部署

> 面向部署的人和现场实施的人：怎么把服务端和客户端跑起来、注册成服务、验证装对了没有、出了问题看哪里。
> 设计见 [DESIGN.md](DESIGN.md)，接口见其中第 5 章。

## 1. 需要准备什么

| 角色 | 装在哪 | 要求 |
|---|---|---|
| 服务端 | 局域网内一台常开的 Windows 电脑或服务器 | Windows 10 及以上；放行一个入站端口（默认 53980） |
| 客户端 | 连着打印机的那台 Windows 电脑 | Windows 10 及以上；打印机的驱动已经装好 |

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
| `--data-dir` | `%ProgramData%\RemotePrint` | 数据库和日志的目录 |
| `--max-copies` | `100` | 一份作业最多的份数 |
| `--max-body-bytes` | `20971520` | 请求体上限，字节；超过返回 413 |
| `--validity` | `00:01:00` | 作业的默认有效期（最长 5 分钟） |
| `--device-wait` | `00:00:05` | 没有设备来领作业时，提交最多等多久 |
| `--transfer-idle` | `00:00:30` | 送 PDF 期间允许连续没有进展的时间 |
| `--grace` | `00:00:30` | 有效期过后留给设备回报结果的时间 |
| `--poll-timeout` | `00:00:30` | 一次长轮询最多挂多久 |
| `--online-window` | `00:00:35` | 设备来领过作业之后，多久之内算在线；不能小于 `--poll-timeout` |

时间一律写成 `时:分:秒`。参数不合法时服务起不来，原因写在控制台和日志里。

### 3.4 数据与日志

| 位置 | 内容 |
|---|---|
| `<数据目录>\remoteprint.db` | 设备登记、作业记录（含每个请求 ID 对应的响应） |
| `<数据目录>\logs\server-yyyyMMdd.log` | 服务端日志，按本机日期一天一个，保留 14 天 |

日志里每个请求一行（方法、路径、状态码、耗时），作业的受理和结束各一行。时间都是本机时间。作业记录目前不会自动清理。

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
3. 提交一份 PDF（把尖括号里的内容换成实际值）：

   ```
   curl -X POST --data-binary @单据.pdf "http://<服务端地址>:53980/api/jobs?deviceId=<设备 ID>&requestId=试打-1&copies=1"
   ```

4. 返回 202 和一段 JSON，里面有 `jobId`；打印机出纸。
5. 查询结果：`GET http://<服务端地址>:53980/api/jobs/<jobId>`，`state` 是 `Completed`。

## 6. 出问题时

| 现象 | 先看什么 |
|---|---|
| 提交返回 503 `DEVICE_OFFLINE` | 目标设备 5 秒内没有来领作业：客户端没连上、设备 ID 写错了，或者它正在打印上一个作业。看客户端的状态行和设备列表 |
| 提交返回 400 `VALIDATION` | 响应里的 `message` 写了哪个参数不对；请求体要以 `%PDF-` 开头 |
| 作业是 `Failed` | `error` 里是原因。常见的有「找不到打印机」（打印机被改名或删除，在客户端里重新选一台并保存）和 PDF 打不开 |
| 作业是 `Expired` | 设备收到作业时已经过了有效期，通常是上一个作业还没打印完；也可能是设备回报的结果没有送到。作业不会补打，需要的话用新的请求 ID 重新提交 |
| 客户端状态行是「连不上服务端」 | 服务端在不在运行；地址和端口对不对；防火墙有没有放行 |
| 测试打印成功了但没出纸 | 打开打印机的队列窗口看有没有卡住的作业：打印机脱机、缺纸、暂停了 |

两端都有日志，时间都是本机时间，可以直接对着看：服务端 `<数据目录>\logs`，客户端 `%LocalAppData%\RemotePrint\logs`。
