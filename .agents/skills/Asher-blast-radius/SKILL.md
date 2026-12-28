---
name: Asher-blast-radius
description: 改前只读影响面与调用链分析技能，在动代码前输出 4 行结构化风险与窄改动策略。
---

# Asher-blast-radius — 改前影响面分析

## One Job

在修改归序代码（尤其是 `v2/`）之前，通过只读检索厘清调用链、跨进程协议影响与测试盲区，并给出窄改动策略。

## Anti-Job

- 严禁修改、创建或删除任何代码、配置或文档文件。
- 严禁展开无关模块的长篇源码科普；严格控制在 4 项结构化输出内。

## 检查要点

1. **跨进程边界**：检查改动是否跨越 `Guixu.Core` → `Guixu.Ipc`（`Protocol.cs` / `AgentServer.cs`）→ `Guixu.Agent` / `Guixu.App` / `Guixu.PreviewHost`。
2. **AOT 与源生成**：检查新增/变更模型是否需要更新 `GuixuJson` / `IpcJson` / `PreviewHostJson`。
3. **数据安全与持久化**：检查是否触及 `FileOps`、`OperationEngine`、`HistoryStore`、`Catalog`、`SuggestionStore`、`AiRouter`、`LegacyImport` 或 JSON/SQLite schema 兼容。
4. **测试覆盖**：定位对应 `v2/tests/Guixu.Core.Tests/*Tests.cs` 与 `v2/tests/ui/selftest.py` 步骤，标出未覆盖路径。

## 输出格式（严格 4 项）

1. **影响文件**：精确列出需修改及联动检查的文件路径。
2. **高危耦合点**：标出跨进程协议、AOT 源生成、文件安全或数据库 schema 风险。
3. **验证覆盖与盲区**：已有自动化测试覆盖范围 + 需新增单测或人工/UI 自检项。
4. **窄改动策略**：最小改动顺序与明确不碰的边界。
