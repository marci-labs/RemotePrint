# 更新日志

本项目所有重要变更都记录于此。格式基于 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循[语义化版本](https://semver.org/lang/zh-CN/)。

## [未发布]

### 新增

- **需求与设计文档**：`docs/REQUIREMENTS.md` 与 `docs/DESIGN.md`，记录已确认的需求边界、设计决策、API 概览、时间窗口和文档转换的验证数据。
- **仓库初始化**：协作约定、工作流、Issue / PR 模板与文档骨架。

### 变更

- **输入格式**：从「只收 PDF」改为服务端接收 Word（docx）、Excel（xlsx）和 PDF，文档由服务端用 LibreOffice 转成 PDF；客户端仍然只处理 PDF。
- **迭代安排**：最短链路先只走 PDF，服务端文档转换单列一个迭代，终态回调顺延。
