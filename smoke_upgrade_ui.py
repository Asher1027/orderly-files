"""Exercise the reliability upgrade through real Tk controls, on test data."""
import copy
import tempfile
import threading
import time
from pathlib import Path
from unittest.mock import patch

from app import App
from core import Organizer, plan
from modern import AnimatedButton
from watcher import WatchScanner, WatchStore, path_key
from smoke_ui import pump


def button(parent, text):
    for child in parent.winfo_children():
        if isinstance(child, AnimatedButton) and child.text == text:
            return child
        found = button(child, text)
        if found:
            return found


def wait_for(app, condition):
    end = time.monotonic() + 10
    while not condition() and time.monotonic() < end:
        app.update()
        time.sleep(.02)
    assert condition(), 'UI state timed out'


def run():
    with tempfile.TemporaryDirectory() as temp:
        base = Path(temp)
        source = base/'来源'
        source.mkdir()
        for name in ('a.txt','b.txt','c.txt','.hidden.txt'):
            (source/name).write_text(name)
        app = App(data_dir=base/'settings')
        errors = []
        app.report_callback_exception = lambda *error:errors.append(error)
        app.after_cancel(app._startup_timer)
        try:
            manager = app.management
            watch = {'id':'one','source':str(source),'profile_id':'library','enabled':True,'new_only':False,'excluded':[]}
            manager.watches = [watch]
            manager.watch_store.save_watches(manager.watches)
            app.folder.set(str(source))
            preview = plan(str(source))
            app.render(preview)
            app.show_skipped(preview)
            app.update()
            details = [w for w in app.winfo_children() if hasattr(w,'details_tree')][-1]
            assert details.details_tree.item('s0','values')[0] == '已跳过'
            details.destroy()

            reached, release = threading.Event(), threading.Event()
            def progress(n, total, name):
                app.report_progress('整理',n,total,name)
                if n == 1 and not reached.is_set():
                    reached.set()
                    release.wait(5)
            app.worker(lambda:app.engine.execute(preview,progress,app.task_control,app.report_phase),app.completed,controllable=True)
            wait_for(app,reached.is_set)
            assert app.progress_frame.winfo_ismapped()
            app.pause_btn.invoke()
            assert app.task_control.paused
            assert app.pause_btn.text == '继续'
            app.cancel_btn.invoke()
            assert app.task_control.cancelled
            release.set()
            pump(app)
            record = app.last_record
            assert [i['status'] for i in record['items']] == ['moved','cancelled','cancelled']
            assert (source/'b.txt').exists() and (source/'c.txt').exists()

            app.show_record_details(record)
            app.update()
            details = [w for w in app.winfo_children() if hasattr(w,'details_tree')][-1]
            details.details_tree.selection_set('0')
            button(details,'撤销选中文件').invoke()
            pump(app)
            assert (source/'a.txt').exists()
            loaded = WatchStore(manager.watch_store.path).load_watches()
            assert path_key(source/'a.txt') in loaded[0]['excluded']
            scanner = WatchScanner(settle_seconds=0,retry_seconds=0)
            scanner.ready(loaded)
            result = scanner.ready(loaded)
            assert str(source/'a.txt') not in result[1]

            app.show_record_details(app.last_record)
            app.update()
            details = [w for w in app.winfo_children() if hasattr(w,'details_tree')][-1]
            details.details_tree.selection_set(('1','2'))
            with patch('app.messagebox.askyesno',return_value=True):
                button(details,'重试选中文件').invoke()
            pump(app)
            assert not (source/'b.txt').exists() and not (source/'c.txt').exists()
            assert len(app.last_record['items']) == 2
            assert app.last_record['retry_of'] == record['id']

            # Late background results cannot override a changed watch policy.
            old_snapshot=copy.deepcopy(manager.watches[0])
            manager.watches[0]['excluded'].append(path_key(source/'future.txt'))
            manager.watch_ready((old_snapshot,[str(source/'future.txt')]))
            assert not app.busy

            manager.show_watchers()
            app.update()
            manager.watch_window.watch_tree.selection_set('0')
            with patch('management_ui.messagebox.askyesno',return_value=True):
                button(manager.watch_window,'解除撤销排除').invoke()
            assert not manager.watches[0]['excluded']
            manager.watch_window.destroy()

            manager.active_watch_id='one'
            app.worker(lambda:(app.task_control.checkpoint(),None)[1],lambda _:None,controllable=True)
            app.cancel_btn.invoke()
            # Cancellation raises in this deliberately empty test task; suppress
            # its presentation while checking the persisted watcher pause.
            with patch('app.messagebox.showerror'):
                pump(app)
            assert not manager.watches[0]['enabled']
            assert not WatchStore(manager.watch_store.path).load_watches()[0]['enabled']
            assert not errors, errors
        finally:
            app.destroy()

        # Startup reconciliation also runs through the real event loop.
        engine=Organizer(base/'settings'/'history')
        remaining=plan(str(source))
        pending={'id':'startup','time':'2026-10-14T12:00:00','root':str(source),
                 'items':[dict(row,status='queued',error='') for row in remaining['rows']]}
        # a.txt remains after selective undo; restored exclusions were cleared.
        assert pending['items']
        engine.save(pending)
        resumed=App(data_dir=base/'settings')
        try:
            wait_for(resumed,lambda:any(r['id']=='startup' and r['items'][0]['status']=='cancelled' for r in resumed.engine.history()))
            pump(resumed)
            assert (source/'a.txt').exists()
        finally:
            resumed.destroy()
        print('PASS: pause/cancel controls, single undo, persistent exclusions, selected retry, stale scan rejection, watcher pause, startup recovery')


if __name__ == '__main__':
    run()
