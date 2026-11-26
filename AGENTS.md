# Dodo AGENTS.md

## 1. 法律、衍生边界与数据隔离（不可违背）
- Dodo 是 PaperTodo 的非商业衍生版（PolyForm Noncommercial 1.0.0 + Additional Permission）：保留上游提交历史、`LICENSE.md`、`REQUIRED-NOTICE.md`、`THIRD-PARTY-NOTICES.md`；保持 `PaperTodo.csproj`、核心命名空间、插件契约与持久化 JSON 字段兼容。固定上游基线 `411078b094f9a22c15ffb2722f0b1cc7d0af0537` 及子模块 `vendor/wpf-notifyicon@59b35037...`，未经明确指示不得推进。
- **数据隔离**：Dodo 数据独占 `dodo-data/`，严禁自动迁移、读取或写入相邻 PaperTodo 目录。
- `website/` 与 `pages.yml` 已停用，不部署官网；发布仅限 `workflow_dispatch`（永不靠推 tag 触发）且 tag/Release 不可覆盖；未实测的多屏/HDR/IME/原生对话框须诚实标注。

## 2. 知识入口与文档归属
- 代码与文档冲突时以 `doc/DECISIONS.md` 和用户目标裁决。大文档按需局部读：`doc/ARCHITECTURE.md`（机制）、`doc/DECISIONS.md`（D-xxx 决策）、`tests/README.md`（测试）、`plugin-samples/README.md`（插件）、`doc/DODO-VERIFICATION.md`（验收）。
- 归属：`doc/ARCHITECTURE.md` 写当前机制，`doc/DECISIONS.md` 写决策原因（规则见其内 `## 维护规则`），本文件仅留高危约束；禁建平行架构文档。PR 标题/描述默认中文（已有英文外部 PR 保持英文）。
- 打包、双语 Changelog、发版与 `README.zh.md` 同步流程见 `.agents/skills/dodo-release-and-changelog/SKILL.md`。

## 3. 产品与数据/持久化硬约束
- **产品边界**：桌面纸片隐喻（不擅加中心任务库/云同步/账号/全局标签归档）；轻量 Markdown（不暗增网络图/复杂表格/附件/块级 HTML）。
- `data.json` 是用户数据非缓存，严禁绕过 `StateStore` 写入；启动解析失败不得覆写空默认，崩溃处理不得走常规强存；常规纸片几何与贴边恢复几何互不覆盖。
- 严禁绕过 `NoteImageStore` 操作 LMDB；图片 GC / ID 复用在可达性不可信时必须 fail-closed。
- 插件数据走 `PaperBodyPluginDataStore`（不复活 `.json.recovered`）；核心保存仅同步内置 Markdown，严禁将第三方 `IPaperBodySession.Commit()` 变成全局保存钩子或在其他纸片外部写入时调用。
- 外部打开笔记临时文件仅校验文件名合法性，不缩窄为固定扩展名白名单。Plugin Host API 与 GUI MCP 写入统一经 `PaperCommandService`。

## 4. 运行时、Edge Capsule 与 UI 陷阱
- **单实例与托盘**：GUI 用单实例 Mutex，但 `--mcp` 必须在 Mutex 前直接分发；`exit`/`quit` 绝不生成默认纸片；托盘用 Hardcodet `TaskbarIcon.IconSource`（不退回 `System.Drawing.Icon` 或轮询弹出）。
- **Edge Capsule（完整细节见 `doc/ARCHITECTURE.md` §6）**：`EdgeCapsulePresenter` 唯一视觉裁决、不分页；`EdgeCapsuleHost` 与 `EdgeCapsuleDragWindow` 绝不复用同一 HWND；WPF 负责形状而 DComp 仅负责平移；切换显式交接（禁全隐藏空窗、禁靠延迟充当证据）；命中以 `InteractiveBounds` 为准，插件 mini 归宿主导管。
- **待办/笔记/资源**：多行粘贴单步撤销；删纸片同步清 `PaperItem.LinkedPaperId`；笔记保持单 `MarkdownTextBox` 与 `MaxLength` 保护；文案同步 4 语种 `.resx`（`ResourceTextVersion` 不参与运行时判断）；主题切换动态刷新 AvalonEdit 与托盘；`EnableToolTips` 不屏蔽设置帮助图标。

## 5. 构建、检查与插件规则
- 主程序构建：`dotnet build PaperTodo.csproj -c Release`（WPF 禁止 `PublishTrimmed` / Native AOT）。
- 统一测试入口：`./tools/testing/Run-Checks.ps1 -Group regression|plugins|persistence|diagnostics|visual|all`；冒烟：`python tools/dodo-smoke.py`。`Dodo CI` 自动覆盖所有 PR 与 `main` 推送；仅非 `main` 分支按 `[debug]`/`[debug-ci]` 触发 `pr-test-debug.yml`。
- `plugin-samples/` 为源码、`plugins/` 为运行产物（剥离 PDB/XML/重复抽象 DLL）；裸 `dotnet publish` 不含插件，Dodo `tools/Release.ps1` 显式打包 `sample.focus-timer.native` 与 `sample.clock.native`。
- `PaperTodo.csproj` `<Version>` 显式维护；改 `README.zh.md` 后必跑 `python .github/scripts/sync_readme.py`（CI 未检）；用户可见改动更新 `CHANGELOG.md` 与 `CHANGELOG.zh.md` 的 `Unreleased`。
