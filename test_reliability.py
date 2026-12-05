"""Reliability checks use temporary files and injected interruptions only."""
import json
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import patch

import core
from core import Organizer, plan, copy_move
from managed import Registry, transfer_plan
from session_state import SessionState
from task_control import TaskControl, ProcessLock
from watcher import WatchScanner, WatchStore, path_key


class ReliabilityTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.source = self.base / 'source'
        self.source.mkdir()
        self.engine = Organizer(self.base / 'history')

    def files(self, count=3):
        for i in range(count):
            (self.source / f'{i}.txt').write_text(f'data-{i}', encoding='utf-8')
        return plan(str(self.source))

    def managed_preview(self):
        self.files(1)
        profile = {'id':'one','name':'资料','path':str(self.base/'library'),'standard':'文件类型',
                   'rules':[{'name':'文档','match':'txt'}],'fallback':'其他'}
        Registry(self.base/'managed.json').save(profile)
        return transfer_plan(profile, folder=str(self.source))

    def test_cancel_after_first_file_and_retry_only_remaining(self):
        control = TaskControl()
        record = self.engine.execute(self.files(), lambda n, total, name: control.cancel() if n == 1 else None, control)
        self.assertEqual([i['status'] for i in record['items']], ['moved','cancelled','cancelled'])
        self.assertEqual(self.engine.task_status(record), 'cancelled')
        retry = self.engine.execute(self.engine.retry_plan(record))
        self.assertEqual(retry['retry_of'], record['id'])
        self.assertTrue(all(i['status'] == 'moved' for i in retry['items']))
        self.assertEqual(len(list((self.source/'文档').glob('*.txt'))), 3)

    def test_paused_task_preserves_remaining_then_resumes(self):
        control, paused = TaskControl(), threading.Event()
        results, errors = [], []
        preview = self.files()

        def progress(n, total, name):
            if n == 1 and not paused.is_set():
                control.pause()
                paused.set()

        def run():
            try:
                results.append(self.engine.execute(preview, progress, control))
            except Exception as exc:
                errors.append(exc)

        thread = threading.Thread(target=run)
        thread.start()
        try:
            self.assertTrue(paused.wait(5))
            self.assertTrue((self.source/'1.txt').exists())
            self.assertTrue(thread.is_alive())
        finally:
            control.resume()
            thread.join(5)
        self.assertFalse(thread.is_alive())
        self.assertFalse(errors)
        self.assertEqual(len(results[0]['items']), 3)

    def test_cancel_wakes_a_paused_task(self):
        control = TaskControl()
        control.pause()
        preview = self.files()
        results = []
        thread = threading.Thread(target=lambda: results.append(self.engine.execute(preview, control=control)))
        thread.start()
        control.cancel()
        thread.join(5)
        self.assertFalse(thread.is_alive())
        self.assertTrue(all(i['status']=='cancelled' for i in results[0]['items']))
        self.assertTrue((self.source/'0.txt').exists())

    def test_single_file_undo_does_not_restore_other_items(self):
        record = self.engine.execute(self.files())
        self.assertEqual(self.engine.undo(record, {1}), (1, []))
        self.assertEqual([i['status'] for i in record['items']], ['moved','undone','moved'])
        self.assertTrue((self.source/'1.txt').exists())
        self.assertFalse((self.source/'0.txt').exists())

    def test_protection_save_failure_prevents_restore(self):
        record = self.engine.execute(self.files(1))
        def fail(source):
            raise OSError('cannot save exclusions')
        restored, errors = self.engine.undo(record, before_restore=fail)
        self.assertEqual(restored, 0)
        self.assertTrue(errors)
        self.assertTrue(Path(record['items'][0]['target']).exists())
        self.assertFalse(Path(record['items'][0]['source']).exists())

    def test_recovery_after_native_move_before_status_save(self):
        preview = self.files(1)
        real_move = core.move_exclusive
        def interrupted(source, target):
            real_move(source, target)
            raise SystemExit('simulated termination')
        with patch('core.move_exclusive', side_effect=interrupted), self.assertRaises(SystemExit):
            self.engine.execute(preview)
        engine = Organizer(self.engine.history_dir)
        record = engine.recover()[0]
        self.assertEqual(record['items'][0]['status'], 'moved')
        self.assertEqual(engine.undo(record), (1, []))

    def test_copy_interruption_cleans_only_own_partial(self):
        preview = self.managed_preview()
        unrelated = Path(preview['root'])/'文档'/'.guixu-unrelated.part'
        unrelated.write_text('keep')
        def interrupted(src, dst, *args):
            dst.write(b'partial')
            raise SystemExit('simulated termination')
        with patch('core.move_exclusive', side_effect=copy_move), patch('core.shutil.copyfileobj', side_effect=interrupted), self.assertRaises(SystemExit):
            self.engine.execute(preview)
        pending = self.engine.history()[0]
        partial = Path(pending['items'][0]['temporary'])
        self.assertTrue(partial.exists())
        record = Organizer(self.engine.history_dir).recover()[0]
        self.assertEqual(record['items'][0]['status'], 'failed')
        self.assertFalse(partial.exists())
        self.assertEqual(unrelated.read_text(), 'keep')
        self.assertTrue(Path(preview['rows'][0]['source']).exists())
        retry = self.engine.execute(self.engine.retry_plan(record))
        self.assertEqual(retry['items'][0]['status'], 'moved')

    def test_publish_interruption_preserves_both_copies(self):
        preview = self.managed_preview()
        real_rename = core.rename_exclusive
        def interrupted(source, target):
            real_rename(source, target)
            raise SystemExit('simulated termination')
        with patch('core.move_exclusive', side_effect=copy_move), patch('core.rename_exclusive', side_effect=interrupted), self.assertRaises(SystemExit):
            self.engine.execute(preview)
        record = self.engine.recover()[0]
        self.assertEqual(record['items'][0]['status'], 'needs_attention')
        self.assertEqual(Path(preview['rows'][0]['source']).read_text(), 'data-0')
        self.assertEqual(Path(preview['rows'][0]['target']).read_text(), 'data-0')
        self.assertFalse(self.engine.retry_plan(record)['rows'])

    def test_target_collision_during_copy_never_overwrites(self):
        preview = self.managed_preview()
        target = Path(preview['rows'][0]['target'])
        original_copy = core.shutil.copyfileobj
        def concurrent(src, dst, *args):
            original_copy(src, dst, *args)
            target.write_text('precious')
        with patch('core.move_exclusive', side_effect=copy_move), patch('core.shutil.copyfileobj', side_effect=concurrent):
            record = self.engine.execute(preview)
        self.assertEqual(record['items'][0]['status'], 'failed')
        self.assertEqual(target.read_text(), 'precious')
        self.assertTrue(Path(preview['rows'][0]['source']).exists())
        self.assertFalse(list(target.parent.glob('.guixu-*.part')))

    def test_source_change_during_copy_preserves_changed_source(self):
        preview = self.managed_preview()
        source, target = Path(preview['rows'][0]['source']), Path(preview['rows'][0]['target'])
        original_copy = core.shutil.copyfileobj
        def concurrent(src, dst, *args):
            original_copy(src, dst, *args)
            source.write_text('new live contents')
        with patch('core.move_exclusive', side_effect=copy_move), patch('core.shutil.copyfileobj', side_effect=concurrent):
            record = self.engine.execute(preview)
        self.assertEqual(record['items'][0]['status'], 'failed')
        self.assertEqual(source.read_text(), 'new live contents')
        self.assertFalse(target.exists())
        self.assertFalse(list(target.parent.glob('.guixu-*.part')))

    def test_removing_source_failure_keeps_both_until_review(self):
        preview = self.managed_preview()
        source, target = Path(preview['rows'][0]['source']), Path(preview['rows'][0]['target'])
        real_unlink = Path.unlink
        def fail(path, *args, **kwargs):
            if path == source:
                raise PermissionError('locked')
            return real_unlink(path, *args, **kwargs)
        with patch('core.move_exclusive', side_effect=copy_move), patch.object(Path,'unlink',fail):
            record = self.engine.execute(preview)
        self.assertEqual(record['items'][0]['status'], 'needs_attention')
        self.assertEqual(source.read_text(), target.read_text())
        self.assertEqual(self.engine.recover()[0]['items'][0]['status'], 'needs_attention')
        target.unlink()
        self.assertEqual(self.engine.recover()[0]['items'][0]['status'], 'failed')
        self.assertEqual(source.read_text(), 'data-0')

    def test_recovery_can_be_rechecked_after_disk_returns(self):
        preview = self.managed_preview()
        record = self.engine.execute(preview)
        record['items'][0]['status'] = 'pending'
        self.engine.save(record)
        root = Path(record['root'])
        detached = self.base/'detached'
        root.rename(detached)
        first = self.engine.recover()[0]
        self.assertEqual(first['items'][0]['status'], 'needs_attention')
        detached.rename(root)
        recovered = self.engine.recover()[0]
        self.assertEqual(recovered['items'][0]['status'], 'moved')
        self.assertTrue(Path(record['items'][0]['target']).exists())

    def test_source_removal_interruption_recovers_as_moved(self):
        preview = self.managed_preview()
        origin = Path(preview['rows'][0]['source'])
        real_unlink = Path.unlink
        def interrupted(path, *args, **kwargs):
            real_unlink(path, *args, **kwargs)
            if path == origin:
                raise SystemExit('simulated termination')
        with patch('core.move_exclusive', side_effect=copy_move), patch.object(Path,'unlink',interrupted), self.assertRaises(SystemExit):
            self.engine.execute(preview)
        record = self.engine.recover()[0]
        self.assertEqual(record['items'][0]['status'], 'moved')
        self.assertTrue(Path(preview['rows'][0]['target']).exists())

    def test_undo_interruption_reconciles_as_restored(self):
        record = self.engine.execute(self.files(1))
        real_move = core.move_exclusive
        def interrupted(source, target):
            real_move(source, target)
            raise SystemExit('simulated termination')
        with patch('core.move_exclusive', side_effect=interrupted), self.assertRaises(SystemExit):
            self.engine.undo(record)
        recovered = self.engine.recover()[0]
        self.assertEqual(recovered['items'][0]['status'], 'undone')
        self.assertTrue((self.source/'0.txt').exists())

    def test_undo_copy_interruption_keeps_archive_and_cleans_partial(self):
        record = self.engine.execute(self.files(1))
        def interrupted(src, dst, *args):
            dst.write(b'partial')
            raise SystemExit('simulated termination')
        with patch('core.move_exclusive', side_effect=copy_move), patch('core.shutil.copyfileobj', side_effect=interrupted), self.assertRaises(SystemExit):
            self.engine.undo(record)
        pending = self.engine.history()[0]
        temporary = Path(pending['items'][0]['temporary'])
        recovered = self.engine.recover()[0]
        self.assertEqual(recovered['items'][0]['status'], 'moved')
        self.assertFalse(temporary.exists())
        self.assertTrue(Path(record['items'][0]['target']).exists())

    def test_queued_recovery_leaves_source_untouched(self):
        preview = self.files(1)
        record = {'id':'interrupted','time':'2026-10-14T00:00:00','root':str(self.source),
                  'items':[dict(preview['rows'][0],status='queued',error='')]}
        self.engine.save(record)
        recovered = self.engine.recover()[0]
        self.assertEqual(recovered['items'][0]['status'], 'cancelled')
        self.assertEqual((self.source/'0.txt').read_text(), 'data-0')

    def test_legacy_json_import_is_idempotent_and_preserves_original(self):
        preview = self.files(1)
        record = {'id':'legacy','time':'2025-01-01T00:00:00','root':str(self.source),
                  'items':[dict(preview['rows'][0],status='pending',error='')]}
        legacy = self.engine.history_dir/'legacy.json'
        content = json.dumps(record)
        legacy.write_text(content)
        engine = Organizer(self.engine.history_dir)
        loaded = engine.history()[0]
        loaded['items'][0]['status'] = 'cancelled'
        engine.save(loaded)
        resumed = Organizer(engine.history_dir)
        self.assertEqual(len(resumed.history()), 1)
        self.assertEqual(resumed.history()[0]['items'][0]['status'], 'cancelled')
        self.assertEqual(legacy.read_text(), content)

    def test_settings_recover_backup_and_preserve_damaged_file(self):
        store = SessionState(self.base/'pending.json')
        store.save({'paths':['first']})
        store.save({'paths':['second']})
        store.path.write_text('{broken')
        resumed = SessionState(store.path)
        self.assertEqual(resumed.load()['paths'], ['first'])
        self.assertIn('上次有效', resumed.warning)
        resumed.save({'paths':['restored']})
        self.assertEqual(list(self.base.glob('*.damaged'))[0].read_text(), '{broken')
        self.assertEqual(json.loads(store.path.with_suffix('.json.bak').read_text())['paths'], ['first'])

    def test_registry_rejects_invalid_structure_and_uses_good_backup(self):
        preview = self.managed_preview()
        registry = Registry(self.base/'managed.json')
        registry.write(registry.profiles)
        registry.path.write_text('[{"rules":42}]')
        resumed = Registry(registry.path)
        self.assertEqual(resumed.profiles[0]['path'], preview['root'])
        self.assertTrue(resumed.warning)

    def test_skipped_details_explain_each_omission(self):
        (self.source/'.hidden.txt').write_text('hidden')
        (self.source/'download.part').write_text('partial')
        (self.source/'sub').mkdir()
        (self.source/'photo.jpg').write_text('photo')
        preview = plan(str(self.source), extensions='txt')
        self.assertEqual(preview['skipped'], 4)
        self.assertEqual(len(preview['skipped_items']), 4)
        self.assertTrue(all(i['reason'] for i in preview['skipped_items']))

    def test_process_lock_rejects_second_owner_then_releases(self):
        first = ProcessLock(self.base/'lock').acquire()
        try:
            with self.assertRaises(ValueError):
                ProcessLock(self.base/'lock').acquire()
        finally:
            first.release()
        with ProcessLock(self.base/'lock'):
            pass

    def test_copy_reports_byte_progress_and_leaves_no_partial(self):
        preview = self.managed_preview()
        events = []
        with patch('core.move_exclusive', side_effect=copy_move):
            record = self.engine.execute(preview, phase=lambda *event: events.append(event))
        self.assertEqual(record['items'][0]['status'], 'moved')
        self.assertTrue(any(e[0]=='复制' and e[1]==e[2] for e in events))
        self.assertTrue(any(e[0]=='校验' for e in events))
        self.assertFalse(list(Path(preview['root']).rglob('.guixu-*.part')))


class WatchPolicyTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.source = self.base/'incoming'
        self.source.mkdir()
        self.now = 0
        self.scanner = WatchScanner(settle_seconds=0,retry_seconds=0,clock=lambda:self.now)
        self.watch = {'id':'watch','source':str(self.source),'profile_id':'one','enabled':True,
                      'new_only':True,'baseline':{},'excluded':[]}

    def test_new_only_preserves_old_and_changed_old_after_restart(self):
        old = self.source/'old.txt'
        old.write_text('old')
        self.watch['baseline'] = WatchScanner.baseline(self.source)
        store = WatchStore(self.base/'watchers.json')
        store.save_watches([self.watch])
        old.write_text('changed old content')
        fresh = self.source/'new.txt'
        fresh.write_text('new')
        watches = WatchStore(store.path).load_watches()
        self.assertIsNone(self.scanner.ready(watches))
        self.assertEqual(self.scanner.ready(watches)[1], [str(fresh)])

    def test_undo_exclusion_survives_restart_and_can_be_released(self):
        restored = self.source/'restored.txt'
        restored.write_text('restored')
        self.watch['excluded'] = [path_key(restored)]
        store = WatchStore(self.base/'watchers.json')
        store.save_watches([self.watch])
        loaded = store.load_watches()
        self.assertIsNone(self.scanner.ready(loaded))
        self.assertIsNone(self.scanner.ready(loaded))
        loaded[0]['excluded'] = []
        self.assertIsNone(self.scanner.ready(loaded))
        self.assertEqual(self.scanner.ready(loaded)[1], [str(restored)])

    def test_sources_are_served_in_rotation(self):
        other = self.base/'other'
        other.mkdir()
        (self.source/'one.txt').write_text('one')
        (other/'two.txt').write_text('two')
        second = dict(self.watch,id='second',source=str(other))
        watches = [self.watch,second]
        self.scanner.ready(watches)
        first = self.scanner.ready(watches)
        next_one = self.scanner.ready(watches)
        self.assertNotEqual(first[0]['id'], next_one[0]['id'])

    def test_bad_watch_structure_recovers_backup(self):
        store = WatchStore(self.base/'watchers.json')
        store.save_watches([self.watch])
        store.save_watches([dict(self.watch,enabled=False)])
        store.path.write_text('[{"id":"oops"}]')
        resumed = WatchStore(store.path)
        self.assertEqual(resumed.load_watches(), [self.watch])
        self.assertTrue(resumed.warning)


if __name__ == '__main__':
    unittest.main()
