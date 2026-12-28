---
name: Asher-healthcheck
description: 归序工作区定期体检与新技能元设计器，防止门禁退化、规则漂移与技能膨胀。
---

# Asher-healthcheck — 工作区体检与元设计器

## One Job

维护归序工作流自身的健康度：日常巡检门禁与技能有效性（模式 A），并在创建新技能前把关职责边界（模式 B）。

## Anti-Job

- 模式 A 全绿时禁止输出冗长汇报（严格只报 1 行）。
- 模式 B 严禁跳过 One Job / Anti-Job / Prove It Works 三问直接创建空泛技能。

## 模式 A：工作区例行体检

1. 运行 `python -X utf8 tools/healthcheck.py`（需要明细时加 `--verbose`）。
2. 检查覆盖：
   - `tools/test_redlines_redfirst.py` 全部故障注入挂红有效
   - `AGENTS.md` ≤ 120 行且保留关键入口引用
   - `RELEASE_CHECKLIST.md` 在 `AGENTS.md`、`Asher-mode`、`Asher-reviewer` 三层绑定完整
   - 6 个 `Asher-*` 技能 frontmatter 与篇幅合规
   - `tools/verify_all.ps1` 无 BOM 纯 ASCII、含防假绿断言；`v2/tests/ui/selftest.py` 退出码传递正常
   - 只读目录洁净度与未提交改动规模
3. 输出规则：全绿只输出 `HEALTHCHECK OK (...)` 单行；有 WARN/FAIL 时列出故障项与最小修复动作。可配合 `/schedule` 定期巡检。

## 模式 B：新技能元设计器

仅当用户或任务明确需要新增技能时触发，创建前必须先回答并核验 3 项：
1. **One Job**：这个技能唯一负责的一件事是什么？能否直接并入现有 6 个 `Asher-*` 技能？
2. **Anti-Job**：它绝对不能碰的目录、命令或越权行为是什么？
3. **Prove It Works**：如何用一条确定性命令或可观测产物证明它真的生效？
