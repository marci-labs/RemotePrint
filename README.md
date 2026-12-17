# RemotePrint

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-10-512BD4.svg)

远程打印服务：业务系统提交 Word / Excel 文档或 PDF，连着打印机的那台 Windows 电脑把它打出来。

> **当前进度**：提交 PDF、Word、Excel 文档，指定的设备打印，查询结果或者等回调，这段链路已经可用。Word / Excel 由服务端用 LibreOffice 转成 PDF。客户端和服务端都有安装包，服务端分完整包（带 LibreOffice）和升级包（不带）；进度见[路线图](docs/ROADMAP.md)。

## 解决什么问题

业务系统的后台需要在固定地点出纸，而打印机接在一台 Windows 电脑上。RemotePrint 把「提交打印」和「驱动打印机」拆在两端：

- **服务端**：接收业务系统提交的文档，需要时用 LibreOffice 转成 PDF，转给目标电脑上的客户端，并给出结果。
- **客户端**：装在连打印机的 Windows 电脑上，把 PDF 渲染后交给打印驱动。

使用者通常在提交后马上走到打印机前取纸，所以整条链路以「及时出纸、及时知道结果」为目标：作业带有有效期，过期就不再打印。

## 特点

- **及时**：作业有效期默认 60 秒，过期即放弃；目标设备不在线时提交直接失败，不排队。
- **明确的结果**：提交返回 jobId，可以查询；作业最终是已完成、失败、已过期三者之一。
- **幂等**：同一个请求 ID 重放不会重复打印。
- **不保存文档**：文档只在转换和转发期间短暂存在，不留存，客户端也不写临时文件。
- **配置简单**：客户端只配服务端地址、显示名称和打印机，带本地测试打印。
- **文档由服务端转换**：收 PDF、Word（docx）、Excel（xlsx），格式按文件内容识别。Word / Excel 由服务端用 LibreOffice 转成 PDF，业务系统不用自己转；文档内容由业务系统生成，打印服务不管模板。
- **终态回调**：提交时给出回调地址，作业结束后服务端主动把结果 POST 过去，没投成的按间隔重试，投递情况可以查。
- **安装包**：客户端一个，服务端两个（完整包带着 LibreOffice，升级包不带），双击安装。服务端的安装程序会注册并启动 Windows 服务、放行入站端口；都支持静默安装和静默卸载。

## 快速开始

1. 取得安装包：从 [GitHub Release](https://github.com/marci-labs/RemotePrint/releases) 下载三个安装包（`SHA256SUMS.txt` 是它们的校验和）。想自己生成时（需要 Inno Setup 7；生成完整包时会下载 LibreOffice 的官方安装包，见[运行与部署](docs/DEPLOYMENT.md)）：

   ```
   installer\build.ps1
   ```

   三个安装包都在 `artifacts\installers\` 下。不方便用安装包时也可以用 zip 包手工部署，做法见部署文档的附录 A。

2. 在服务端电脑上运行 `RemotePrint-Server-Setup-Full-<版本>.exe`（完整包，第一次安装用它；以后升级用不带 `-Full` 的升级包），按向导走。装完服务已经在运行，默认监听 53980 端口。
3. 在连打印机的电脑上运行 `RemotePrint-Client-Setup-<版本>.exe`，装完打开客户端：填服务端地址、选打印机、点「测试打印」，然后保存。之后客户端一直在任务栏右下角的通知区域（托盘）里运行，关掉设置窗口也不会退出。
4. 提交一份文档（PDF、docx、xlsx 都可以）：

   ```
   curl -X POST --data-binary @单据.docx "http://<服务端地址>:53980/api/jobs?deviceId=<设备 ID>&requestId=试打-1&copies=1"
   ```

   想让服务端主动通知结果，再加上 `&callbackUrl=<业务系统的地址>`，做法见[运行与部署](docs/DEPLOYMENT.md)第 7 章。

详细的步骤、参数和排障见[运行与部署](docs/DEPLOYMENT.md)，接口见[设计文档](docs/DESIGN.md)第 5 章。

## 文档

- [需求](docs/REQUIREMENTS.md) · [设计](docs/DESIGN.md) · [运行与部署](docs/DEPLOYMENT.md) · [协作流程](docs/WORKFLOW.md) · [路线图](docs/ROADMAP.md) · [更新日志](CHANGELOG.md)

## 开发环境

- .NET 10 SDK（版本由根目录 `global.json` 固定在 10.x）
- Windows（客户端与端到端测试需要打印驱动）
- LibreOffice（服务端转换文档用；版本固定，见[设计文档](docs/DESIGN.md)决策 25）。本机没有它时，真跑转换的测试会如实报告为跳过，其余测试照常跑
- Inno Setup 7（只在生成安装包时需要，见[运行与部署](docs/DEPLOYMENT.md)）

```
dotnet build RemotePrint.slnx
dotnet test RemotePrint.slnx
```

参与开发请先读 [AGENTS.md](AGENTS.md) 与 [CONTRIBUTING.md](CONTRIBUTING.md)。

## 许可证

[MIT](LICENSE)。随安装包分发的第三方组件（LibreOffice）见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
