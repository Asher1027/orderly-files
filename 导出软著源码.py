"""Export the project's application source in a fixed, reviewable order."""
from pathlib import Path

from version import APP_VERSION

ROOT = Path(__file__).resolve().parent
FILES = (
    'entry.py', 'workbench.py', 'qt_helpers.py', 'catalog.py', 'file_preview.py',
    'managed.py', 'core.py', 'history_store.py', 'task_control.py', 'watcher.py',
    'session_state.py', 'runtime_paths.py', 'version.py', 'app.py',
    'management_ui.py', 'modern.py', 'backdrop.py',
)


def main():
    output = ROOT / '软著材料' / f'归序-{APP_VERSION}-自研源码汇总.txt'
    output.parent.mkdir(exist_ok=True)
    with output.open('w', encoding='utf-8', newline='\n') as stream:
        for name in FILES:
            source = (ROOT / name).read_text(encoding='utf-8')
            stream.write(f'# ===== {name} =====\n')
            stream.write(source)
            if not source.endswith('\n'):
                stream.write('\n')
            stream.write('\n')
    print(output)


if __name__ == '__main__':
    main()
