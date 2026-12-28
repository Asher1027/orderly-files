"""主窗口自检的运行器。

在临时文件夹里准备样例，单独启动一个后台服务（独立管道、独立数据目录、临时回收区），
运行 Guixu.App --selftest，打印每一步的结果，最后清理。窗口会出现几秒，但不抢焦点；
不动剪贴板，不模拟鼠标和键盘。

    python -X utf8 tests/ui/selftest.py [light|dark] [截图目录]

需要先原生编译后台服务（artifacts/agent）并以 Release 构建界面。
"""
import json
import os
import shutil
import subprocess
import sys
import time
import uuid
from pathlib import Path

v2 = Path(__file__).resolve().parents[2]
agent = Path(os.environ['GUIXU_AGENT_EXE']) if os.environ.get('GUIXU_AGENT_EXE') else (v2 / 'artifacts' / 'agent' / 'Guixu.Agent.exe')
app = Path(os.environ['GUIXU_APP_EXE']) if os.environ.get('GUIXU_APP_EXE') else (v2 / 'src' / 'Guixu.App' / 'bin' / 'Release' / 'net10.0-windows10.0.19041.0' / 'win-x64' / 'Guixu.App.exe')
theme = sys.argv[1] if len(sys.argv) > 1 else 'light'
shots = Path(sys.argv[2]) if len(sys.argv) > 2 else None

scratch = Path(os.environ['TEMP']) / f'guixu-ui-{uuid.uuid4().hex[:8]}'
folder = scratch / '工作区'
(folder / '子文件夹').mkdir(parents=True)
(folder / 'a.txt').write_text('a', encoding='utf-8')
(folder / '子文件夹' / 'b.txt').write_text('b', encoding='utf-8')
data = scratch / 'data'
recycle = scratch / 'recycle'
recycle.mkdir()
report = scratch / 'report.json'
pipe = 'ui-' + uuid.uuid4().hex[:6]

env = dict(os.environ, DOTNET_ROOT=str(Path(os.environ['LOCALAPPDATA']) / 'Microsoft' / 'dotnet'))
server = subprocess.Popen([str(agent), '--data', str(data), '--pipe', pipe, '--recycle', str(recycle), '--settle', '0.3'],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
failed = 1
try:
    for _ in range(50):
        if subprocess.run([str(agent), '--pipe', pipe, '--ping'], capture_output=True).returncode == 0:
            break
        time.sleep(0.1)
    started = time.perf_counter()
    ui = subprocess.run([str(app), '--selftest', str(report), '--open', str(folder), '--pipe', pipe, '--data', str(data), '--theme', theme],
                        env=env, timeout=120, capture_output=True)
    print(f'界面退出码 {ui.returncode}，用时 {time.perf_counter() - started:.1f} 秒')
    if report.exists():
        result = json.loads(report.read_text(encoding='utf-8'))
        for step in result['steps']:
            print(('  通过  ' if step['ok'] else '  失败  ') + f"{step['step']}（{step['ms']} 毫秒）" + ('' if step['ok'] else f"：{step['problem']}"))
        print(f"通过 {result['passed']}，失败 {result['failed']}；界面进程工作集 {result['workingSetMB']} MB")
        failed = result['failed']
    else:
        print('没有生成报告。界面的异常日志在 %LOCALAPPDATA%\\Guixu2\\logs\\ui-errors.log')
    if shots is not None:
        shots.mkdir(parents=True, exist_ok=True)
        for shot in scratch.glob('report.*.png'):
            shutil.copy(shot, shots / shot.name.replace('report.', f'{theme}.'))
finally:
    subprocess.run([str(agent), '--pipe', pipe, '--stop'], capture_output=True)
    try:
        server.wait(timeout=10)
    except subprocess.TimeoutExpired:
        server.kill()
    shutil.rmtree(scratch, ignore_errors=True)
sys.exit(1 if failed else 0)
