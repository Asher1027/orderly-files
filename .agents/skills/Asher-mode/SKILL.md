---
name: Asher-mode
description: 归序项目日常开发单入口交付模式。自动走「复述边界 → 剧本匹配 → 最小改动 → 门禁留证 → 独立二审 → 清理交付」闭环。
---

# Asher-mode — 归序单入口交付模式

## One Job

作为归序（重点护航 `v2/`）的默认开发交付入口，按固定 5 步完成从需求对齐到带证据交付的完整闭环。

## Anti-Job

- 严禁越过 `AGENTS.md` 中的任何 Anti-Job 红线（只读目录、禁自动 `git push`/打包、文件零静默覆盖、AOT 禁反射 JSON、Regex 超时、SQL 参数化、AI Key 脱敏、中文路径构建防护）。
- 严禁未跑 `tools/verify_all.ps1` 或无实跑证据直接宣称完成。
- 严禁在需求/验收标准模糊时靠猜直接大改代码。

## 执行协议（5 步闭环）

### Step 1：对齐边界
- 用 3 行复述：**本次目标**、**验收标准**、**明确不碰的范围**。
- 若存在歧义或多种设计路线，先向用户提出 2–4 个选择题收敛，再动代码。
- 涉及发版、版本号、打包脚本、`LegacyImport` 或高危文件引擎改动时，先读 `RELEASE_CHECKLIST.md`。

### Step 2：自动匹配剧本
- **Bug 修复**：先写或运行最小复现（优先落为 `Guixu.Core.Tests` 失败用例），确认挂红后再修。
- **Feature 新增**：先执行 `Asher-blast-radius` 明确影响文件与耦合点，按窄改动策略实现。
- **构建 / 配置 / 打包**：先核对 `v2/Directory.Build.props`、`.csproj` AOT 属性与工具链路径，再改配置。
- **Refactor 重构**：先跑基线测试留档，保持对外行为与协议不变，分小步验证。

### Step 3：最小实现
- 只改直接相关文件；新增 C# JSON 类型同步注册到源生成上下文（`GuixuJson`/`IpcJson`/`PreviewHostJson`）。
- 同步补充对应单元测试（`v2/tests/Guixu.Core.Tests/`），覆盖正常路径与边界/异常路径。

### Step 4：强制门禁、留证与二审
1. 运行统一门禁：
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1
   ```
   发版前改用 `-ReleaseReady`。
2. 涉及 `Guixu.App` 界面或交互改动时，补跑 `python -X utf8 v2/tests/ui/selftest.py light`（或 `-IncludeUiSelfTest`）并检查结果与截图。
3. 涉及 `Guixu.Core` 文件/安全引擎、`Guixu.Ipc`、`AiRouter`、`tools/` 或发版配置的高风险改动，启动独立只读子 Agent 按 `.agents/skills/Asher-reviewer/SKILL.md` 二审；修复全部 P0/P1 后复跑门禁直至全绿。

### Step 5：清理与证据交付
- 审视 `git diff`，清理无关改动与调试残留（复杂 diff 调用 `Asher-unslop`）。
- 精简汇报：**做了什么**、**实跑门禁与测试结果**、**二审结论与残余风险**。
