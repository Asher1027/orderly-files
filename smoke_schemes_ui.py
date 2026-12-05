"""Check the scheme editor and destination adjustment using temporary files."""
import tempfile
import time
from pathlib import Path
from unittest.mock import patch

from PySide6.QtCore import QTimer
from PySide6.QtWidgets import QApplication, QComboBox, QDialog, QDialogButtonBox, QPushButton, QTableView

from managed import Registry, import_plan, preset
from workbench import Workbench


def run():
    app = QApplication.instance() or QApplication([])
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        library = root / '托管'
        library.mkdir()
        alternate = library / '自选'
        alternate.mkdir()
        source = root / '合同.pdf'
        source.write_text('合同', encoding='utf-8')
        profile = {'id': 'one', 'name': '托管', 'path': str(library), 'standard': '文件类型',
                   'rules': preset('文件类型'), 'fallback': '其他文件'}
        Registry(root / 'settings' / 'managed.json').write([profile])
        window = Workbench(root / 'settings')
        window.show()
        app.processEvents()
        def wait():
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline:
                app.processEvents()
                if not window.jobs and not window.configuring and not window.indexing:
                    return
                time.sleep(.01)
            raise TimeoutError('工作台操作超时')
        try:
            wait()
            print('ready', flush=True)
            errors = []
            def edit_dialog():
                print('editing', flush=True)
                dialog = next(w for w in app.topLevelWidgets() if isinstance(w, QDialog) and w.windowTitle().startswith('分类规则'))
                try:
                    template = next(c for c in dialog.findChildren(QComboBox) if c.findText('办公票据') >= 0)
                    template.setCurrentText('办公票据')
                    next(b for b in dialog.findChildren(QPushButton) if b.text() == '应用模板').click()
                    dialog.findChild(QDialogButtonBox).button(QDialogButtonBox.Save).click()
                except Exception as exc:
                    errors.append(repr(exc))
                    dialog.reject()
            QTimer.singleShot(100, edit_dialog)
            window.edit_rules('one')
            print('saved dialog', flush=True)
            assert not errors, errors
            wait()
            profile = window.registry.profiles[0]
            assert profile['standard'] == '组合条件'
            preview = import_plan(profile, [str(source)])
            assert preview['rows'][0]['reason'].startswith('组合条件')
            window.show_plan(preview)
            print('preview open', flush=True)
            app.processEvents()
            table = next(t for t in window.plan_dialog.findChildren(QTableView) if t.model() is window.plan_model)
            table.selectRow(0)
            with patch('workbench.QFileDialog.getExistingDirectory', return_value=str(alternate)):
                next(b for b in window.plan_dialog.findChildren(QPushButton) if b.text() == '调整选中目的地').click()
            print('destination changed', flush=True)
            assert Path(preview['rows'][0]['target']) == alternate / source.name
            assert preview['rows'][0]['reason'] == '用户指定目的地'
            window.plan_dialog.close()
            print('PASS: template editing, rule explanation, destination adjustment')
        finally:
            window.close()
            app.processEvents()


if __name__ == '__main__':
    run()
