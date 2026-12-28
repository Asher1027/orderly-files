# RELEASE_CHECKLIST.md — 归序 2.0 发版前必核清单

> 涉及发版、版本号变更、打包安装器、跨版本导入或高危文件迁移改动时必读。机器无法替代的项目需人工逐项确认。

## 1. 版本与自动化门禁

- [ ] `v2/src/Guixu.App/Guixu.App.csproj`、`Guixu.Agent.csproj`、`Guixu.PreviewHost.csproj` 的 `<Version>` 已改为正式版本号（移除 `-alpha` / `-beta` / `-rc`）。
- [ ] `powershell -ExecutionPolicy Bypass -File tools/verify_all.ps1 -ReleaseReady` 全绿通过（`0 FAIL`、`0 WARN`）。
- [ ] `python -X utf8 tools/healthcheck.py` 通过。

## 2. 原生编译、UI 自检与打包产物

- [ ] Native AOT 发布 `Guixu.Agent` 与 `Guixu.PreviewHost` 无 AOT/Trim 警告。
- [ ] `python -X utf8 v2/tests/ui/selftest.py light` 与 `dark` 均通过（`失败 0`），检查输出截图无文字截断、重叠或异常空白。
- [ ] 运行 `python -X utf8 v2/packaging/build_v2_release.py --version <版本号>` 后，核对 `release/v<版本号>/SHA256.json` 摘要与安装包/便携包一致。
- [ ] 若启用代码签名，核验 `Guixu.App.exe`、`Guixu.Agent.exe`、`Guixu.PreviewHost.exe` 及 Setup 安装包的数字签名与时间戳有效。

## 3. 文件安全与跨版本恢复（人工实测）

- [ ] 跨盘迁移大文件并中途取消：确认源文件完整、临时 `.part` 副本按恢复逻辑清理，无静默覆盖。
- [ ] 同名文件冲突：确认自动编号或安全跳过，目标已有文件未被覆盖。
- [ ] 整批撤销与单文件撤销：确认文件回到原位且自动监测排除生效。
- [ ] 1.4.0 数据导入：确认 `Guixu.Agent --import-legacy` 后 1.4.0 原目录文件时间戳与内容零改动，导入的监测来源默认停用。

## 4. 隐私与 AI 配置核对

- [ ] 通过“配置导出”生成 JSON，人工检查文件内不含 `api_key_protected`、`api_key_hint` 或任何明文密钥。
- [ ] AI 路由关闭时抓包或检查日志，确认零外部网络请求。

## 5. 洁净 Windows 环境验收

- [ ] 在未安装 .NET SDK 与 Python 的 Windows x64 机器上验证便携版解压启动与安装版安装/卸载。
- [ ] 验证系统托盘常驻、悬浮球拖拽、Windows 系统通知按钮及 `Alt+S` 全局搜索快捷键。
