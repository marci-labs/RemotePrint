# RemotePrint 工作流（GitHub）

> 版本：2 · 落地：2026-12-11（迭代 0，仓库初始化）· 更新：2026-12-15（CI 里构建安装包）、2026-12-16（CI 里真装一次服务端包）、2026-12-16（发布工作流）。
> 修改本文件、门禁规则或流程模板属于**流程治理迭代**，普通迭代不做。

## 1. 平台与仓库事实

| 项 | 事实 |
|---|---|
| 权威仓库 | `github.com/marci-labs/RemotePrint`（公开；远端 `origin` 为唯一权威） |
| 默认分支 | `master` |
| 任务载体 | GitHub Issue（[迭代任务模板](../.github/ISSUE_TEMPLATE/iteration.md)立项；缺陷 / 功能沿用各自模板） |
| 变更载体 | 短主题分支 + PR |
| 合并方式 | squash；PR 标题 = Conventional Commits（中文说明为主） |
| 分支清理 | 仓库开启合并后自动删除远端分支；本地分支合并后手动清理 |
| 门禁 | ruleset「master 门禁」：必须 PR（仅 squash）+ 禁强推；**管理员无豁免名单** |
| 必需检查 | 「构建与测试」——CI 工作流随第一个代码迭代合入后加入门禁。新增必需检查的次序：先让带该 job 的 PR 验证全绿，合并后立即补进门禁，避免 job 未入库时必需检查自锁；改名 / 增删必须**先改门禁再改 ci.yml**（删除方向），避免出现无保护窗口 |
| 日常 CI | 随第一个代码迭代建立：push master / 全部 PR / 手动。三个作业：「构建与测试」（Windows，dotnet 构建 + 测试，必需检查）、「服务端（Linux）构建与测试」、「构建安装包」（Windows：`installer\build.ps1` 生成三个安装包，`installer\verify.ps1` 核对文件名、版本号和大小，`installer\smoke.ps1` 把服务端升级包在运行器上静默装一次——服务注册并运行、接口应答、再装一次、卸载，上传为构建附件 `installers`，保留 14 天；不在门禁里，红了不挡合并） |
| 发布 | 记账 PR（版本、路线图、CHANGELOG）合并后推送 `v*` tag（如 `v0.1.0`）→ 发布工作流 `release.yml`：构建并测试、生成三个安装包、核对、真装一次服务端包，然后发布到 GitHub Release（三个安装包和 `SHA256SUMS.txt`，发布说明取自 CHANGELOG 里该版本的段落，由 `installer\release.ps1` 整理）。标签必须和 `Directory.Build.props` 的版本号一致，CHANGELOG 里必须已经有该版本的段落，否则工作流失败、不发布。除发版 tag 外不推其他 tag |

## 2. 日常迭代流程

1. **立项**：从「迭代任务」模板建 Issue，写清目标与依据 / 范围 / 验收标准（AC-xx）/ 启动命令。
2. **恢复上下文**：新会话读 `AGENTS.md` → 本文件 → Issue 全文（含评论）→ 相关文档（DESIGN / REQUIREMENTS / ROADMAP 状态总览）。不重新初始化流程。
3. **实施**：从最新 `master` 切短主题分支（建议 `iter/<N>-<slug>`、`fix/<slug>`、`feat/<slug>`）；严格按 Issue 范围，新想法开新 Issue 或记入 DESIGN「未决问题」。
4. **本地检查**：`dotnet build` + `dotnet test`。不用历史结果充当本轮结果。
5. **提 PR**：正文按 PR 模板；关联 Issue 用 `#N` 普通引用——**验收未完成时禁用 `Closes` / `Fixes` 等关闭关键词**（避免代码一合并就提前结项）。
6. **CI 与复审**：必需检查必须针对**最新提交**全绿；旧提交的绿灯不覆盖新提交。自查清单按 PR 模板如实勾选。
7. **合并**：squash；合并后回读 master 提交与 PR 状态确认落地；清理本地分支。
8. **结项或待验收**：
   - 验收完成 → 验收证据（AC-xx 逐条：通过 / 失败 / 跳过 + 证据链接）回写 Issue → 关闭 Issue；ROADMAP 状态总览更新一行（✅ + Issue 链接），CHANGELOG 随 PR 更新。
   - 验收滞后（真机 / 用户 / 长测）→ Issue 打 `待验收` 标签**保持开放**，欠账项与恢复条件写进 Issue；结项时关闭。

发版记账（版本号 / ROADMAP / CHANGELOG）同样走 PR；tag 只推 `v*`。

## 3. 事实源唯一

| 事实 | 权威位置 |
|---|---|
| 本轮需求 / 范围 / 决议 / 进度 / 验收 | Issue（正文 + 评论） |
| 变更内容与检查证据 | PR + Actions 运行记录 |
| 迭代索引与状态总览 | [ROADMAP.md](ROADMAP.md)（结项时更新一行） |
| 版本正文 | [CHANGELOG.md](../CHANGELOG.md) + GitHub Release |
| 架构与关键技术决策 | [DESIGN.md](DESIGN.md) 决策表 |
| 验收欠账 | 打 `待验收` 标签的 Issue |
| 契约行为 | 代码 + DESIGN.md「API 概览」等章节 |

同一事实只在一处维护，其他位置只留链接；Issue / PR 已能接续时不另建本地交接文件。

## 4. 风险裁剪

- **轻量**（文案 / 文档 / 局部小修）：Issue 与 PR 描述可精简（问题 / 验证 / 剩余三段）；CI 门禁不变。
- **标准**（默认）：模板全字段；界面变更附真实界面验收证据；回归测试随风险补充。
- **强化**（跨端公共契约：打印 API / 作业模型 / 设备与服务端之间的接口；权限 / 数据迁移）：先更新 DESIGN 文档再改代码（AGENTS 既有约束）；PR 附兼容影响与回退方式；合并后增加真机 / 集成复验。

## 5. 选配未启用

Issue 自动巡检、合并队列、GitHub Projects 看板、规格驱动（Gherkin / TDD / 变异测试）、多会话 worktree 并行——启用任一项需开流程治理迭代评估收益与代价。
