---
name: Asher-correct
description: 历史提交与返工反刍技能：从真实踩坑提炼确定性规则，并以 Red-First 故障注入验证后固化进 tools/check_redlines.py。
---

# Asher-correct — 错误反刍与 Red-First 固化

## One Job

复盘 `git log` 修复提交、评审打回项或线上/本机返工，将重复发生（≥ 2 次）或高危数据/安全类教训转化为机器硬拦截规则并经 Red-First 挂红验真。

## Anti-Job

- 严禁把机器可拦截的错误继续堆写成 `AGENTS.md` 自然语言注意事项。
- 严禁上线未经 `tools/test_redlines_redfirst.py` 故障注入挂红验证的新规则。
- 严禁在故障注入测试中隐式依赖当前仓库文件状态（必须显式构造/注入故障）。

## 执行步骤

1. **收集样本**：读取近期修复提交（`git -c safe.directory=<repo> log -n 20 --stat`）或本次返工/二审记录，提炼可静态判定的失败模式。
2. **判定落点**：
   - 单次偶发业务 Bug → 补 `v2/tests/Guixu.Core.Tests/` 回归单测。
   - 重复 ≥ 2 次或涉及文件安全 / AOT / 密钥 / 构建红线 → 编码为新规则 `Rnn` 加入 `tools/check_redlines.py`。
3. **Red-First 验真**：
   - 在 `tools/test_redlines_redfirst.py` 中基于沙箱副本显式注入该故障，确认新规则准确返回 `FAIL`（`[RED-OK]`）。
   - 确认真实仓库基线 `0 FAIL`（若发现仓库现存红灯，先向用户汇报并修通基线）。
4. **全量复验**：运行 `python -X utf8 tools/test_redlines_redfirst.py` 与 `powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1` 全绿后交付。
