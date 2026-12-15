# Dodo AGENTS.md

## 衍生与隔离
- Dodo 是 PaperTodo 的非商业衍生版（PolyForm Noncommercial 1.0.0 + Additional Permission）：保留上游提交历史、`LICENSE.md`、`REQUIRED-NOTICE.md`、`THIRD-PARTY-NOTICES.md`；保持 `PaperTodo.csproj`、核心命名空间、插件契约与持久化 JSON 字段兼容。固定上游基线 `411078b094f9a22c15ffb2722f0b1cc7d0af0537` 及子模块 `vendor/wpf-notifyicon@59b35037...`，未经明确指示不得推进。
- **数据隔离**：Dodo 数据独占 `dodo-data/`，严禁自动迁移、读取或写入相邻 PaperTodo 目录。
- `website/` 与 `pages.yml` 已停用，不部署官网；发布仅限 `workflow_dispatch`（永不靠推 tag 触发）且 tag/Release 不可覆盖；未实测的多屏/HDR/IME/原生对话框须诚实标注。

机制见 `doc/ARCHITECTURE.md`，决策及冲突按用户目标和 `doc/DECISIONS.md` 处理，不另建架构文档。测试、验收、插件分别查 `tests/README.md`、`doc/DODO-VERIFICATION.md`、`plugin-samples/README.md`。PR 默认中文，外部英文 PR 保持英文。

## 数据边界
- **产品边界**：桌面纸片隐喻（不擅加中心任务库/云同步/账号/全局标签归档）；轻量 Markdown（不暗增网络图/复杂表格/附件/块级 HTML）。
- `data.json` 是用户数据非缓存，严禁绕过 `StateStore` 写入；启动解析失败不得覆写空默认，崩溃处理不得走常规强存；常规纸片几何与贴边恢复几何互不覆盖。
- 严禁绕过 `NoteImageStore` 操作 LMDB；图片 GC / ID 复用在可达性不可信时必须 fail-closed。
- 插件数据走 `PaperBodyPluginDataStore`（不复活 `.json.recovered`）；核心保存仅同步内置 Markdown，严禁将第三方 `IPaperBodySession.Commit()` 变成全局保存钩子或在其他纸片外部写入时调用。
- 外部打开笔记临时文件仅校验文件名合法性，不缩窄为固定扩展名白名单。Plugin Host API 与 GUI MCP 写入统一经 `PaperCommandService`。

## 桌面交互
- `--mcp` 在 GUI Mutex 前分发，`exit`/`quit` 不生成默认纸片。托盘保持 Hardcodet `TaskbarIcon.IconSource`，不用轮询。
- Edge Capsule 改动先读 `doc/ARCHITECTURE.md` §6。保持独立宿主与拖动 HWND，显式交接，禁止用延迟掩盖空窗。
- **待办/笔记/资源**：多行粘贴单步撤销；删纸片同步清 `PaperItem.LinkedPaperId`；笔记保持单 `MarkdownTextBox` 与 `MaxLength` 保护；文案同步 4 语种 `.resx`（`ResourceTextVersion` 不参与运行时判断）；主题切换动态刷新 AvalonEdit 与托盘；`EnableToolTips` 不屏蔽设置帮助图标。

## 验证与交付
- 回归见 `tools/testing/Run-Checks.ps1`，冒烟见 `tools/dodo-smoke.py`。禁 WPF 裁剪和 Native AOT。
- 插件改 `plugin-samples/`，`plugins/` 是产物。裸 publish 不含插件。打包、双语日志及 README 同步按 `.agents/skills/dodo-release-and-changelog/SKILL.md`。
- `PaperTodo.csproj` `<Version>` 显式维护；改 `README.zh.md` 后必跑 `python .github/scripts/sync_readme.py`；用户可见改动更新 `CHANGELOG.md` 与 `CHANGELOG.zh.md` 的 `Unreleased`。
