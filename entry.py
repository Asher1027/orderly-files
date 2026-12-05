"""Default Qt workspace entry; --classic retains the previous Tk interface."""
import json
import sys
import tempfile
import time
from pathlib import Path

from runtime_paths import default_data_dir
from version import APP_VERSION


def release_self_test(result_path):
    from PySide6.QtWidgets import QApplication
    from PIL import Image
    from catalog import Catalog
    from managed import Registry, import_plan
    from workbench import Workbench
    application=QApplication.instance() or QApplication(['归序自检'])
    application.setQuitOnLastWindowClosed(False)
    with tempfile.TemporaryDirectory() as temp:
        base=Path(temp)
        first,second=base/'资料库甲',base/'资料库乙'
        first.mkdir()
        second.mkdir()
        note=first/'你好工作台.txt'
        note.write_text('你好，归序。',encoding='utf-8')
        Image.new('RGB',(16,16),'#6976d5').save(first/'预览图片.png')
        profiles=[{'id':key,'name':root.name,'path':str(root),'standard':'文件类型',
                   'rules':[{'name':'文档','match':'txt'}],'fallback':'其他文件'} for key,root in [('a',first),('b',second)]]
        Registry(base/'settings'/'managed.json').write(profiles)
        window=Workbench(base/'settings')
        failures=[]
        window.notify=failures.append
        def wait(predicate=None):
            deadline=time.monotonic()+25
            while time.monotonic()<deadline:
                application.processEvents()
                idle=not window.jobs and not window.active_control and not window.indexing and not window.query_timer.isActive() and not window.preview_timer.isActive()
                if idle and (predicate is None or predicate()):
                    if failures:
                        raise AssertionError(failures)
                    return
                time.sleep(.01)
            raise TimeoutError('工作台自检超时：'+str(failures))
        try:
            wait(lambda:window.file_model.rowCount()==2)
            window.search.setText('你好')
            wait(lambda:window.file_model.rowCount()==1)
            window.file_table.selectRow(0)
            wait(lambda:'你好，归序。' in window.text_preview.toPlainText())
            original_id=window.file_model.rows[0]['id']
            window.catalog.set_labels([original_id],tags='自检',favorite=True)
            preview=import_plan(profiles[1],[str(note)])
            window.start_plan(preview)
            wait()
            row=window.catalog.query(text='你好')['rows'][0]
            assert row['id']==original_id and row['tags']==['自检'] and row['favorite']
            assert not note.exists()
            window.undo_record(window.last_record)
            wait()
            row=window.catalog.query(text='你好')['rows'][0]
            assert note.exists() and row['id']==original_id and row['tags']==['自检']
            report={'ok':True,'version':APP_VERSION,'workbench':True,'catalog':True,'preview':True,
                    'tag_move_undo':True,'logo':not window.windowIcon().isNull(),
                    'default_data_dir':str(default_data_dir()),
                    'portable':getattr(sys,'frozen',False) and (Path(sys.executable).parent/'便携模式.flag').is_file()}
        finally:
            window.close()
            application.processEvents()
    Path(result_path).write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')


def main():
    if '--classic' in sys.argv:
        from app import App
        App().mainloop()
        return
    if len(sys.argv)==3 and sys.argv[1]=='--self-test':
        try:
            release_self_test(sys.argv[2])
        except Exception:
            import traceback
            Path(sys.argv[2]).write_text(json.dumps({'ok':False,'error':traceback.format_exc()},ensure_ascii=False,indent=2),encoding='utf-8')
            raise SystemExit(1)
        return
    from PySide6.QtWidgets import QApplication, QMessageBox
    from workbench import Workbench
    application=QApplication(sys.argv)
    application.setApplicationName('归序')
    application.setApplicationVersion(APP_VERSION)
    try:
        window=Workbench()
    except Exception as exc:
        QMessageBox.critical(None,'无法启动归序',str(exc))
        return
    window.show()
    application.exec()


if __name__=='__main__':
    main()
