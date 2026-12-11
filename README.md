# RemotePrint

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-10-512BD4.svg)

远程打印服务：业务系统提交 PDF，连着打印机的那台 Windows 电脑把它打出来。

## 解决什么问题

业务系统的后台需要在固定地点出纸，而打印机接在一台 Windows 电脑上。RemotePrint 把「提交打印」和「驱动打印机」拆在两端：

- **服务端**：接收业务系统的打印请求，转给目标电脑上的客户端，并给出结果。
- **客户端**：装在连打印机的 Windows 电脑上，把 PDF 渲染后交给打印驱动。

使用者通常在提交后马上走到打印机前取纸，所以整条链路以「及时出纸、及时知道结果」为目标：作业带有有效期，过期就不再打印。

## 特点

- **只收 PDF**：文档由业务系统生成，打印服务不管模板和排版。
- **及时**：作业有效期默认 60 秒，过期即放弃。
- **明确的结果**：提交返回 jobId，可以查询；作业结束时可以回调业务系统。
- **幂等**：同一个请求 ID 重放不会重复打印。
- **不保存文档**：PDF 只经过服务端转发，不落盘。
- **配置简单**：客户端只配服务端地址、显示名称和打印机，带本地测试打印。

## 文档

- [协作流程](docs/WORKFLOW.md) · [路线图](docs/ROADMAP.md) · [更新日志](CHANGELOG.md)
- 需求与设计文档由迭代 1 建立，见路线图。

## 开发环境

- .NET 10 SDK（版本由根目录 `global.json` 固定在 10.x）
- Windows（客户端与端到端测试需要打印驱动）

参与开发请先读 [AGENTS.md](AGENTS.md) 与 [CONTRIBUTING.md](CONTRIBUTING.md)。

## 许可证

[MIT](LICENSE)
