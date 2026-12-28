# AGENTS.md — 归序（Orderly Files）工程规则

- **技能目录**：`.agents/skills/`（默认单入口：`Asher-mode`）
- **开发范围**：v1（根目录 Python）已停止开发并冻结，专注维护 `v2/`（`Guixu.Core` / `Guixu.Ipc` / `Guixu.Agent` / `Guixu.App` / `Guixu.PreviewHost`）。
- **工具链提示**：.NET 10 SDK 位于 `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`，`tools/verify_all.ps1` 自动解析。

## Anti-Job 反向禁令（不可逾越）

1. **只读目录禁改**：严禁修改、删除或覆盖 `vendor/`、`third_party/`、`release/`、`软著材料/`。
2. **高危发布与 Git 禁自动执行**：严禁自动执行 `git push`、改写历史（`rebase`/`reset --hard`）或自动运行正式发布脚本（`v2/packaging/build_v2_release.py`、`build_release.py`）。
3. **文件零静默覆盖**：用户文件操作（`FileOps` / `OperationEngine` / `Organizer` / `AutomationEngine` / `BatchRename` / `DuplicateScanner` / `RecycleArea`）严禁 `File.Move/Copy(..., overwrite: true)`、`MoveFileEx(..., 1)` 及裸 `Directory.Delete(..., true)`；`LegacyImport` 对 1.4.0 数据目录严格只读。
4. **Native AOT 与安全红线**：
   - `Guixu.Core` / `Guixu.Ipc` / `Guixu.Agent` / `Guixu.PreviewHost` 严禁反射版 `JsonSerializer`，必须使用源生成 `JsonTypeInfo`（`GuixuJson` / `IpcJson` / `PreviewHostJson`）。
   - `v2/src/` 中所有运行时 `Regex` 必须显式传入 `TimeSpan` 超时（禁 `InfiniteMatchTimeout`）。
   - 严禁拼接或插值 SQL 条件值，必须参数化查询。
   - 严禁硬编码 API Key / Token；AI Key 仅允许 DPAPI 密文字段 `api_key_protected`；配置导出必须调用 `WithoutSecrets()`。
5. **中文路径构建防护**：严禁移除 `v2/Directory.Build.props` 中 `Guixu.App` 的纯英文外部 `BaseIntermediateOutputPath`（防止 `mt.exe` 失败）。

## 必读清单触发规则

涉及以下任一变更时，执行前**必读** `RELEASE_CHECKLIST.md`，并以 `-ReleaseReady` 模式验收：
- 修改版本号、安装包配置（`.iss`）或发布打包脚本
- 准备发布便携版 / 安装版或签名产物
- 修改跨版本数据导入（`LegacyImport`）或核心落盘迁移/回收逻辑

## 统一交付门禁

```powershell
# 日常交付全量门禁（默认专注 v2：红线 + v2 单测 + v2 构建；如需兼容回归可加 -IncludeV1）
powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1

# 发布就绪门禁（调试残留与 -alpha/-beta 版本号升级为硬 FAIL）
powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1 -ReleaseReady

# UI 端到端自检（需已发布 Agent 且 Release 构建 App，会短暂弹窗）
powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1 -IncludeUiSelfTest

# 单独运行红线检查 / Red-First 自测 / 工作区体检
python -X utf8 tools/check_redlines.py
python -X utf8 tools/test_redlines_redfirst.py
python -X utf8 tools/healthcheck.py
```

## 工程偏好

- **窄改动优先**：只改当前任务直接相关的文件与代码行，不顺手重构无关代码。
- **确定性先于文档**：同类错误发生 2 次或涉及高危安全红线，直接编码进 `tools/check_redlines.py` + `tools/test_redlines_redfirst.py`，不堆进本文件。
- **写 / 审分离**：高风险改动（文件引擎、IPC、AI 路由、构建/打包、红线脚本）交付前派发独立只读子 Agent 按 `Asher-reviewer` 二审。
- **证据交付**：每次交付附 `verify_all.ps1` 真实退出码与测试计数；UI 变动附 `v2/tests/ui/selftest.py` 实跑结果或截图。

## 技能入口索引

| 技能 | 路径 | 职责 |
|---|---|---|
| `Asher-mode` | `.agents/skills/Asher-mode/SKILL.md` | 日常开发单入口闭环（复述 → 剧本 → 窄改动 → 门禁留证 → 二审） |
| `Asher-blast-radius` | `.agents/skills/Asher-blast-radius/SKILL.md` | 改前只读影响面与耦合分析（4 行结构化结论） |
| `Asher-reviewer` | `.agents/skills/Asher-reviewer/SKILL.md` | 独立只读二审清单（输出 LGTM / NEEDS_FIX + P0/P1） |
| `Asher-correct` | `.agents/skills/Asher-correct/SKILL.md` | 历史提交与返工反刍，固化为红线与 Red-First 用例 |
| `Asher-healthcheck` | `.agents/skills/Asher-healthcheck/SKILL.md` | 工作区定期体检 + 新技能元设计器 |
| `Asher-unslop` | `.agents/skills/Asher-unslop/SKILL.md` | 提交前清理 diff 冗余 + 提炼个人工程习惯 |
