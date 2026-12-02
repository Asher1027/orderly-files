# 手测：主窗口与资源管理器之间的剪贴板和拖放。自检（tests\ui\selftest.py）覆盖不到这两样：
# 自检不动你的剪贴板，也不模拟鼠标。
#
# 用法（在 v2 目录下，Windows PowerShell）：
#   powershell -ExecutionPolicy Bypass -File tests\manual\main-window.ps1
#
# 它会：在临时目录建「工作区」（C 盘）和「另一个盘」（v2\artifacts 下，通常是 D 盘），各放几个样例文件；
# 单独启动一个后台服务（独立管道和数据目录，回收区也在临时目录），再打开主窗口。
# 关掉主窗口后，脚本停止这个后台服务并删除所有临时文件。你的真实数据和回收区都不受影响。

param(
    [string]$App = (Join-Path $PSScriptRoot '..\..\src\Guixu.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\Guixu.App.exe'),
    [string]$Agent = (Join-Path $PSScriptRoot '..\..\artifacts\agent\Guixu.Agent.exe')
)
$ErrorActionPreference = 'Stop'
$App = (Resolve-Path $App).Path
$Agent = (Resolve-Path $Agent).Path
$env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'

$id = [guid]::NewGuid().ToString('N').Substring(0, 8)
$scratch = Join-Path $env:TEMP "guixu-manual-$id"
$work = Join-Path $scratch '工作区'
$other = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\..\artifacts')).Path "manual-$id\另一个盘"
$data = Join-Path $scratch 'data'
$recycle = Join-Path $scratch 'recycle'
foreach ($folder in @($work, (Join-Path $work '子文件夹'), $other, $recycle)) { New-Item -ItemType Directory -Force $folder | Out-Null }
Set-Content -Path (Join-Path $work '报告.txt') -Value '报告' -Encoding UTF8
Set-Content -Path (Join-Path $work '预算.csv') -Value 'a,b' -Encoding UTF8
Set-Content -Path (Join-Path $other '跨盘文件.txt') -Value '跨盘' -Encoding UTF8
$pipe = "manual-$id"

$server = Start-Process -FilePath $Agent -ArgumentList @('--data', "`"$data`"", '--pipe', $pipe, '--recycle', "`"$recycle`"") -WindowStyle Hidden -PassThru
Start-Sleep -Milliseconds 500

Write-Host ''
Write-Host '请在打开的主窗口里逐项试，每项看列表和底部的反馈条：'
Write-Host "  1. 在资源管理器里打开 $work，复制「报告.txt」，回到归序按 Ctrl+V：出现「报告 (2).txt」"
Write-Host '  2. 在资源管理器里剪切「预算.csv」，到归序的「子文件夹」里按 Ctrl+V：文件移过来，资源管理器里的消失'
Write-Host '  3. 在归序里选中「报告.txt」按 Ctrl+C，到资源管理器的空白处粘贴：得到副本'
Write-Host "  4. 从资源管理器把 $other 里的「跨盘文件.txt」拖进归序：跨盘是复制，原文件还在"
Write-Host '  5. 在归序里把一个文件拖到「子文件夹」那一行上：移进子文件夹；按住 Ctrl 拖则是复制'
Write-Host '  6. 每做完一步可以按 Ctrl+Z 或点反馈条上的「撤销」，再看时间线（左下角）'
Write-Host '  7. 选中一个文件按 Shift+Delete：先弹确认，确认后不进回收区'
Write-Host '  8. 选中文件按空格键打开快速预览（图片支持缩放旋转、CSV 表格化、方向键切换、再按空格关闭）'
Write-Host '  9. 右键文件夹可固定到收藏夹、展开侧栏此电脑下的文件夹树、在预览面板添加标签，以及点「整理此文件夹」/「整理到…」预览并撤销'
Write-Host ' 10. 按 Ctrl+T 新建标签页、Ctrl+W 关闭标签页'
Write-Host ''
Write-Host '关掉主窗口后脚本会自动清理。'

try {
    $ui = Start-Process -FilePath $App -ArgumentList @('--open', "`"$work`"", '--pipe', $pipe, '--data', "`"$data`"") -PassThru
    $ui.WaitForExit()
}
finally {
    & $Agent --pipe $pipe --stop | Out-Null
    if (-not $server.WaitForExit(10000)) { $server.Kill() }
    Remove-Item -Recurse -Force $scratch -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force (Split-Path $other) -ErrorAction SilentlyContinue
    Write-Host '已清理临时文件并停止测试用的后台服务。'
}
