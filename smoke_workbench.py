"""Exercise actual Qt controls on temporary data, including background tasks."""
import copy
import json
import sys
import tempfile
import threading
import time
from pathlib import Path
from unittest.mock import patch

from PIL import Image
from PySide6.QtCore import Qt,QMimeData,QUrl,QPoint,QPointF,QCoreApplication
from PySide6.QtGui import QDragEnterEvent,QDropEvent
from PySide6.QtWidgets import QApplication,QPushButton,QTableView,QMessageBox,QComboBox

from managed import Registry,import_plan,preset
from session_state import SessionState
from watcher import WatchScanner,path_key
from workbench import Workbench


def find_button(parent,text):
    return next(b for b in parent.findChildren(QPushButton) if b.text()==text)


def run():
    application=QApplication.instance() or QApplication([])
    application.setQuitOnLastWindowClosed(False)
    failures=[]
    previous=sys.excepthook
    sys.excepthook=lambda kind,value,trace:failures.append(f'{kind.__name__}: {value}')
    with tempfile.TemporaryDirectory() as temp:
        base=Path(temp)
        first,second,downloads=base/'资料甲',base/'资料乙',base/'下载区'
        for folder in (first,second,downloads):
            folder.mkdir()
        note=first/'会议纪要.txt'
        note.write_text('这是工作台的中文预览。',encoding='utf-8')
        Image.new('RGB',(640,400),'#828fe0').save(first/'封面.png')
        (first/'说明.md').write_text('# 项目资料',encoding='utf-8')
        (first/'参考.pdf').write_bytes(b'%PDF sample')
        pending=base/'未整理 文件.txt'
        pending.write_text('keep')
        (downloads/'以前下载.txt').write_text('old')
        profiles=[{'id':key,'name':root.name,'path':str(root),'standard':'文件类型','rules':preset('文件类型'),'fallback':'其他文件'} for key,root in [('a',first),('b',second)]]
        Registry(base/'settings'/'managed.json').write(profiles)
        SessionState(base/'settings'/'pending.json').save({'paths':[str(pending)],'selected_id':'b','recursive':True,'extensions':''})
        window=Workbench(base/'settings')
        window.notify=failures.append
        window.show()
        def wait(predicate=None):
            deadline=time.monotonic()+20
            while time.monotonic()<deadline:
                application.processEvents()
                if failures:
                    raise AssertionError(failures)
                idle=not window.jobs and not window.active_control and not window.indexing and not window.configuring and not window.query_timer.isActive() and not window.preview_timer.isActive()
                if (predicate is not None and predicate()) or (predicate is None and idle):
                    return
                time.sleep(.01)
            raise TimeoutError(f'Qt UI timed out, jobs={len(window.jobs)}, index={window.indexing}, op={bool(window.active_control)}')
        try:
            wait()
            assert window.file_model.rowCount()==4
            assert window.pending_paths==[str(pending)] and window.target.currentData()=='b'
            assert {p.name for p in first.iterdir()}=={'会议纪要.txt','封面.png','说明.md','参考.pdf'}
            window.extension.setText('png')
            wait()
            assert window.file_model.rowCount()==1
            window.file_table.selectRow(0)
            wait()
            assert window.image_preview.pixmap() and not window.image_preview.pixmap().isNull()
            window.extension.clear()
            window.search.setText('会议')
            wait()
            window.file_table.selectRow(0)
            wait()
            assert '中文预览' in window.text_preview.toPlainText()
            original_id=window.file_model.rows[0]['id']
            window.tags_edit.setText('项目资料,重要')
            window.tags_btn.click()
            wait()
            window.favorite_btn.click()
            wait()
            assert window.catalog.query(tag='重要',favorites=True)['total']==1
            window.open_selected()
            # Replace the platform opener before its queued callback is delivered.
            with patch('workbench.QDesktopServices.openUrl',return_value=True) as opener:
                wait()
                assert opener.call_count==1
            window.copy_paths()
            assert application.clipboard().text()==str(note)

            # Qt URL drops preserve Chinese names/spaces and never move implicitly.
            area=window.stack.parentWidget()
            mime=QMimeData()
            mime.setUrls([QUrl.fromLocalFile(str(note)),QUrl.fromLocalFile(str(note))])
            enter=QDragEnterEvent(QPoint(20,20),Qt.CopyAction,mime,Qt.LeftButton,Qt.NoModifier)
            QCoreApplication.sendEvent(area,enter)
            drop=QDropEvent(QPointF(20,20),Qt.CopyAction,mime,Qt.LeftButton,Qt.NoModifier)
            QCoreApplication.sendEvent(area,drop)
            assert window.pending_paths.count(str(note))==1 and note.exists()
            window.clear_pending()
            assert pending.exists() and note.exists()
            window.accept_paths([str(note)])
            window.target.setCurrentIndex(window.target.findData('b'))
            window.preview_import()
            wait()
            assert len(window.plan_model.rows)==1 and note.exists()
            index=window.plan_model.index(0,0)
            window.plan_model.setData(index,Qt.Unchecked,Qt.CheckStateRole)
            assert 0 in window.plan_model.excluded
            window.plan_model.setData(index,Qt.Checked,Qt.CheckStateRole)
            window.plan_confirm.click()
            wait()
            tagged_record=copy.deepcopy(window.last_record)
            row=window.catalog.query(text='会议')['rows'][0]
            assert row['id']==original_id and row['favorite'] and '重要' in row['tags']
            assert not note.exists()

            # Pause at a file boundary, search while paused, then cancel and retry.
            incoming=base/'暂停测试'
            incoming.mkdir()
            files=[]
            for i in range(3):
                path=incoming/f'{i}.txt'
                path.write_text(str(i))
                files.append(str(path))
            preview=import_plan(profiles[1],files)
            reached,release=threading.Event(),threading.Event()
            execute=window.engine.execute
            def controlled(plan,progress=None,control=None,phase=None):
                def progress_hook(n,total,name):
                    if progress:
                        progress(n,total,name)
                    if n==1 and not reached.is_set():
                        reached.set()
                        release.wait(10)
                return execute(plan,progress_hook,control,phase)
            with patch.object(window.engine,'execute',side_effect=controlled):
                window.start_plan(preview)
                wait(reached.is_set)
                window.pause_btn.click()
                assert window.active_control.paused
                release.set()
                window.navigation.setCurrentItem(window.navigation.topLevelItem(0))
                window.search.setText('封面')
                wait(lambda:window.file_model.rowCount()==1 and window.file_model.rows[0]['name']=='封面.png' and not window.query_timer.isActive())
                assert window.active_control.paused
                window.cancel_btn.click()
                wait()
            cancelled=window.last_record
            assert [i['status'] for i in cancelled['items']]==['moved','cancelled','cancelled']
            assert (incoming/'1.txt').exists() and (incoming/'2.txt').exists()
            window.retry_record(cancelled)
            wait()
            assert len(window.plan_model.rows)==2
            window.plan_confirm.click()
            wait()
            assert not (incoming/'1.txt').exists() and not (incoming/'2.txt').exists()

            window.show_record(tagged_record)
            window.record_dialog.findChild(QTableView).selectRow(0)
            find_button(window.record_dialog,'撤销所选').click()
            wait()
            assert note.exists()
            restored=window.catalog.query(text='会议')['rows'][0]
            assert restored['id']==original_id and '重要' in restored['tags']
            window.record_dialog.close()

            # The new monitor UI defaults to excluding its initial contents.
            window.show_watchers()
            next(c for c in window.watch_dialog.findChildren(QComboBox) if c.findText('自动执行')>=0).setCurrentText('自动执行')
            with patch('workbench.QFileDialog.getExistingDirectory',return_value=str(downloads)):
                find_button(window.watch_dialog,'添加来源').click()
            wait()
            assert window.watches[0]['new_only']
            fresh=downloads/'自动归档.txt'
            fresh.write_text('new file')
            window.watch_scanner=WatchScanner(settle_seconds=0,retry_seconds=0)
            window.watch_tick()
            wait()
            window.watch_tick()
            wait()
            assert not fresh.exists()
            automatic=window.last_record
            window.undo_record(automatic)
            wait()
            assert fresh.exists() and path_key(fresh) in window.watches[0]['excluded']
            snapshot=copy.deepcopy(window.watches)
            window.watch_tick()
            wait()
            assert fresh.exists() and (downloads/'以前下载.txt').exists()
            window.watch_dialog.close()

            window.show_history()
            wait()
            assert window.history_model.rowCount()>=4
            window.history_dialog.close()
            window.select_library('a')
            window.search.clear()
            window.extension.setText('png')
            wait()
            window.file_table.selectRow(0)
            wait()
            window.resize(1040,680)
            application.processEvents()
            assert window.file_table.width()>250 and window.image_preview.width()>=120
            window.resize(1320,850)
            application.processEvents()
            output=Path(__file__).parent/'build'/'qa'
            output.mkdir(parents=True,exist_ok=True)
            assert window.grab().save(str(output/'workbench-1.2.0.png'))
            window.clear_pending()
            window.accept_paths([str(pending)])
            wait()
        finally:
            window.close()
            application.processEvents()
        resumed=Workbench(base/'settings')
        resumed.notify=failures.append
        window=resumed
        try:
            wait()
            assert window.pending_paths==[str(pending)]
            assert window.catalog.query(tag='重要',favorites=True)['total']==1
            assert window.watches==snapshot
        finally:
            window.close()
            application.processEvents()
            sys.excepthook=previous
        assert not failures,failures
        print('PASS: Qt browsing/search/preview, labels/favorites, URL drop, readonly registration, move/undo, pause/search/cancel/retry, watcher policy, history, restart, window layout')


if __name__=='__main__':
    run()
