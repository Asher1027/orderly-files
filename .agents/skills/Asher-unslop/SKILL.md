---
name: Asher-unslop
description: 提交前 diff 清理去冗余与个人工程习惯提炼技能（unslop + automate-me）。
---

# Asher-unslop — 去冗余与习惯固化

## One Job

在交付或提交前清除 AI/开发残留噪音并复跑门禁（模式 A），以及提炼重复出现 ≥ 2 次的个人偏好固化进工作流（模式 B）。

## Anti-Job

- 严禁在清理阶段顺手改动需求逻辑或重构无关模块。
- 严禁清理完不复跑 `tools/verify_all.ps1` 就直接交付。

## 模式 A：提交前去冗余（默认）

1. 检查当前 `git status` 与 `git diff`（注意使用 `-c safe.directory=<repo>`）。
2. 逐项清理：
   - 与本次任务无关的顺手改动、空白/格式漂移
   - 未使用的引用、死代码、重复工具函数、过度防御包装
   - 解释显而易见代码的废话注释、临时 `Debug.WriteLine` / `Console.WriteLine` / `TODO(debug)`
   - 临时测试目录或日志残留
3. 清理完成后强制重跑 `powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1`，确保全绿无回退。

## 模式 B：习惯提炼（automate-me）

当用户明确触发或连续 ≥ 2 次纠正同一工程偏好时：
1. 归类该偏好：
   - 可由静态规则或脚本判定 → 固化进 `tools/check_redlines.py` + `tools/test_redlines_redfirst.py`。
   - 属于交互/流程习惯 → 精简写入 `.agents/skills/Asher-mode/SKILL.md`（或 `AGENTS.md`，保持 ≤ 120 行）。
2. 运行 `python -X utf8 tools/healthcheck.py` 验证规则与文档上限未破线。
