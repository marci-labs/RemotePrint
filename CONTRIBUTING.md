# 贡献指南

感谢你考虑为 RemotePrint 贡献！

## 开发环境

- .NET 10 SDK（版本由根目录 `global.json` 固定在 10.x：使用本机已安装的最高的 10.0.x；装有更高主版本的 SDK 也不会被用到）
- Windows（客户端与端到端测试需要打印驱动）

## 提交规范

- 使用 [Conventional Commits](https://www.conventionalcommits.org/)：`feat:` / `fix:` / `test:` / `docs:` / `chore:`，中文说明为主
- `master` 受门禁保护：变更走**短分支 + PR**，必需检查全绿后 squash 合并（流程见 [docs/WORKFLOW.md](docs/WORKFLOW.md)）
- 发版 = 更新 `docs/ROADMAP.md` 与 `CHANGELOG.md` 后推送 `v*` tag

## 文档

改代码前请先读仓库根目录的 `AGENTS.md`（协作约束与完成定义）和 `docs/DESIGN.md`（架构决策记录）。

关键约定：

- 文档与注释使用中文；代码标识符使用英文
- 涉及公共契约变更（打印 API、作业模型、设备接口），先讨论并更新文档再改代码
- 仓库内容不得出现公司 / 业务线品牌名称
