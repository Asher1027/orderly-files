# Qt 6.10.2 组件许可与归属说明

> **本文档说明**：说明归序使用的 Qt / PySide6 组件来源，供用户查阅对应许可证、归属信息和源码。此目录是第三方材料，不属于归序自研源码。

## 使用的组件

归序工作台使用 PySide6-Essentials 6.10.2 和 shiboken6 6.10.2。界面直接使用 QtCore、QtGui、QtWidgets，相关库及图像、平台插件以动态文件随应用分发，未修改其源码。

Qt for Python 来自 Qt 项目。PySide6 的软件包元数据列出 LGPL-3.0-only、GPL-2.0-only 或 GPL-3.0-only 许可选项。归序使用其中的开源组件，各第三方组件仍遵循自己的许可证。此处同时保留官方许可正文和上游组件归属信息。

## 目录

- `pyside-setup/LICENSES/`：Qt for Python 的许可正文。
- `qtbase/`：Qt 基础组件的许可正文、第三方归属与对应许可文件。
- `qtsvg/`：相关 SVG 组件的许可与归属材料。
- `sources.json`：固定源码版本、仓库地址和归档摘要。

文件按上游原文保留。部分归属文件引用源码文件内的许可声明，因此目录中也可能有第三方源码文件。这些文件仅用于保留原文，不由归序执行。

## 对应源码与重新构建

对应版本均为 `v6.10.2`：

- [Qt for Python 源码](https://github.com/pyside/pyside-setup/tree/v6.10.2)
- [Qt Base 源码](https://github.com/qt/qtbase/tree/v6.10.2)
- [Qt SVG 源码](https://github.com/qt/qtsvg/tree/v6.10.2)
- [Qt for Python 构建说明](https://doc.qt.io/qtforpython-6/building_from_source/index.html)
- [归序源码](https://github.com/Asherzxh/orderly-files)

归序的本地构建使用 `requirements.txt` 中的组件，执行 `build_release.py` 生成目录式程序与安装包。Qt 相关动态文件保留在程序的 `_internal` 子目录中。调试或替换这些库时，保持对应接口兼容，并遵循原组件许可证。
