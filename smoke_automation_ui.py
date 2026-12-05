"""Exercise suggestion and pause flows with temporary files."""
import tempfile
import time
from pathlib import Path

from PySide6.QtWidgets import QApplication, QTableView, QPushButton

from managed import Registry, preset
from watcher import WatchScanner
from workbench import Workbench


def run():
    app=QApplication.instance() or QApplication([])
    app.setQuitOnLastWindowClosed(False)
    with tempfile.TemporaryDirectory() as temp:
        root=Path(temp)
        source=root/'下载'
        target=root/'托管'
        source.mkdir()
        target.mkdir()
        Registry(root/'settings'/'managed.json').write([{'id':'p','name':'托管','path':str(target),
            'standard':'文件类型','rules':preset('文件类型'),'fallback':'其他文件'}])
        window=Workbench(root/'settings')
        window.show()
        def wait():
            deadline=time.monotonic()+20
            while time.monotonic()<deadline:
                app.processEvents()
                if not window.jobs and not window.indexing and not window.configuring and not window.active_control:
                    return
                time.sleep(.01)
            raise TimeoutError('自动分类操作超时')
        try:
            app.processEvents()
            wait()
            watch={'id':'w','source':str(source),'profile_id':'p','enabled':True,'new_only':True,
                   'baseline':{},'excluded':[],'mode':'suggest'}
            window.watch_store.save_watches([watch])
            window.watches=[watch]
            window.watch_scanner=WatchScanner(settle_seconds=0,retry_seconds=60)
            file=source/'课程.pdf'
            file.write_text('课程',encoding='utf-8')
            window.watch_tick(); wait()
            window.watch_tick(); wait()
            assert file.exists() and window.suggestions['w']==[str(file)]
            window.show_watchers()
            table=next(t for t in window.watch_dialog.findChildren(QTableView) if t.model() is window.watch_model)
            table.selectRow(0)
            next(b for b in window.watch_dialog.findChildren(QPushButton) if b.text()=='查看建议').click()
            wait()
            assert window.plan_model.rows[0]['source']==str(file) and file.exists()
            window.plan_dialog.close()
            window.pause_all_watches()
            assert not window.watches[0]['enabled']
            assert not window.watch_store.load_watches()[0]['enabled']
            window.watch_dialog.close()
            window.watches[0].update(enabled=True,mode='auto')
            window.watch_store.save_watches(window.watches)
            window.watch_scanner=WatchScanner(settle_seconds=0,retry_seconds=0)
            offline=root/'暂时离线'
            target.rename(offline)
            window.watch_tick(); wait()
            assert file.exists() and '暂不可用' in window.statusBar().currentMessage()
            offline.rename(target)
            window.watch_tick(); wait()
            window.watch_tick(); wait()
            assert not file.exists()
            window.undo_record(window.last_record); wait()
            assert file.exists()
            if window.tray:
                window.hide_to_tray()
                assert not window.isVisible()
                window.show_from_tray()
                assert window.isVisible()
            print('PASS: suggestions, pause, offline recovery, undo, tray when available')
        finally:
            window.close()
            app.processEvents()


if __name__=='__main__':
    run()
