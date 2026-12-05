"""Index/metadata checks, with real temporary files and failure injection."""
import copy
import os
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image

from catalog import Catalog, normalized_tags
from core import Organizer, copy_move, signature
from file_preview import preview_file, TEXT_LIMIT
from managed import Registry, import_plan, preset


class CatalogTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base=Path(self.temp.name)
        self.first=self.base/'资料甲'
        self.second=self.base/'资料乙'
        self.first.mkdir()
        self.second.mkdir()
        self.profiles=[{'id':key,'name':root.name,'path':str(root),'standard':'文件类型','rules':preset('文件类型'),'fallback':'其他文件'} for key,root in [('a',self.first),('b',self.second)]]
        self.catalog=Catalog(self.base/'data'/'catalog.sqlite3')
        self.catalog.sync_libraries(self.profiles)
        self.engine=Organizer(self.base/'data'/'history')

    def put(self,name='报告.txt',text='hello'):
        path=self.first/name
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_text(text,encoding='utf-8')
        return path

    def scan_file(self,name='报告.txt'):
        path=self.put(name)
        self.catalog.scan()
        return path,self.catalog.query(text=path.name)['rows'][0]

    def test_registration_is_read_only_and_imports_old_profiles(self):
        file=self.put()
        registry=Registry(self.base/'data'/'managed.json')
        registry.write(self.profiles)
        old_signature=signature(file)
        before=list(self.first.iterdir())
        self.catalog.sync_libraries(Registry(registry.path).profiles)
        self.assertEqual(list(self.first.iterdir()),before)
        self.assertEqual(signature(file),old_signature)
        self.assertEqual(len(self.catalog.libraries()),2)

    def test_recursive_scan_skips_temporary_hidden_and_hidden_folders(self):
        self.put('子目录/有效.pdf')
        self.put('.hidden.txt')
        self.put('.hidden/inside.txt')
        self.put('download.part')
        self.catalog.scan()
        rows=self.catalog.query()['rows']
        self.assertEqual([r['name'] for r in rows],['有效.pdf'])

    def test_unicode_casefold_and_literal_wildcards(self):
        self.put('会议报告.TXT')
        self.put('Straße.txt')
        self.put('100%_完成.txt')
        self.catalog.scan()
        self.assertEqual(self.catalog.query(text='STRASSE')['total'],1)
        self.assertEqual(self.catalog.query(text='会议',extension='.txt')['total'],1)
        self.assertEqual(self.catalog.query(text='%_')['total'],1)
        self.assertEqual(self.catalog.query(text="' OR 1=1 --")['total'],0)

    def test_type_date_size_sort_and_pagination_filters(self):
        first=self.put('a.txt','a')
        second=self.put('b.md','bb')
        self.put('c.txt','ccc')
        os.utime(first,ns=(1_000_000_000,1_000_000_000))
        self.catalog.scan()
        self.assertEqual(self.catalog.query(extension='TXT,.md',min_size=2,max_size=2)['rows'][0]['name'],'b.md')
        self.assertEqual(self.catalog.query(since=second.stat().st_mtime_ns)['total'],2)
        self.assertEqual(self.catalog.query(sort='size',descending=True,limit=1,offset=1)['rows'][0]['size'],2)
        self.assertEqual(self.catalog.query(sort='DROP TABLE files')['total'],3)

    def test_nested_libraries_do_not_duplicate_files_in_all_view(self):
        child=self.first/'子库'
        child.mkdir()
        self.put('子库/inside.txt')
        self.put('outside.txt')
        profiles=self.profiles+[dict(self.profiles[0],id='nested',path=str(child))]
        self.catalog.sync_libraries(profiles)
        self.catalog.scan()
        self.assertEqual(self.catalog.query()['total'],2)
        self.assertEqual(self.catalog.query(library_id='a')['total'],2)
        self.assertEqual(self.catalog.query(library_id='nested')['total'],1)

    def test_tags_favorites_and_library_favorites_persist(self):
        path,row=self.scan_file()
        old_signature=signature(path)
        self.catalog.set_labels([row['id']],tags='工作, 重要,工作,WORK,work',favorite=True)
        self.catalog.favorite_library('b',True)
        resumed=Catalog(self.catalog.path)
        result=resumed.query(tag='work',favorites=True)
        self.assertEqual(result['total'],1)
        self.assertEqual(len(result['rows'][0]['tags']),3)
        self.assertEqual(resumed.libraries()[0]['id'],'b')
        self.assertEqual(signature(path),old_signature)
        resumed.set_labels([row['id']],tags='',favorite=False)
        self.assertEqual(resumed.query(favorites=True)['total'],0)

    def test_same_path_replacement_does_not_inherit_labels(self):
        path,row=self.scan_file()
        self.catalog.set_labels([row['id']],tags='原文件',favorite=True)
        replacement=self.base/'replacement.txt'
        replacement.write_text('replacement')
        os.replace(replacement,path)
        self.catalog.scan()
        current=self.catalog.query()['rows'][0]
        self.assertNotEqual(current['id'],row['id'])
        self.assertEqual(current['tags'],[])
        self.assertFalse(current['favorite'])

    def test_stale_selection_cannot_label_replacement(self):
        path,row=self.scan_file()
        replacement=self.base/'replacement.txt'
        replacement.write_text('replacement')
        os.replace(replacement,path)
        with self.assertRaises(ValueError):
            self.catalog.set_labels([row['id']],tags='不应该写入')
        self.assertEqual(self.catalog.tags(),[])

    def test_modifying_existing_file_keeps_its_labels(self):
        path,row=self.scan_file()
        self.catalog.set_labels([row['id']],tags='我的标签')
        path.write_text('modified contents with another length')
        self.catalog.scan()
        current=self.catalog.query()['rows'][0]
        self.assertEqual(current['id'],row['id'])
        self.assertEqual(current['tags'],['我的标签'])

    def test_missing_file_hidden_by_default_and_preserves_labels(self):
        path,row=self.scan_file()
        self.catalog.set_labels([row['id']],tags='保留',favorite=True)
        path.unlink()
        self.catalog.scan()
        self.assertEqual(self.catalog.query()['total'],0)
        missing=self.catalog.query(include_missing=True)['rows'][0]
        self.assertFalse(missing['present'])
        self.assertEqual(missing['tags'],['保留'])

    def test_offline_library_retains_index_and_reports_error(self):
        path,row=self.scan_file()
        self.catalog.set_labels([row['id']],tags='离线')
        offline=self.base/'disconnected'
        self.first.rename(offline)
        self.catalog.scan()
        self.assertEqual(self.catalog.query()['total'],1)
        self.assertTrue(next(l for l in self.catalog.libraries() if l['id']=='a')['error'])
        offline.rename(self.first)
        self.catalog.scan()
        self.assertEqual(self.catalog.query(tag='离线')['total'],1)
        self.assertFalse(next(l for l in self.catalog.libraries() if l['id']=='a')['error'])

    def test_cancelled_scan_retains_existing_entries(self):
        path,row=self.scan_file()
        self.put('new.txt')
        stop=threading.Event()
        stop.set()
        self.catalog.scan(stop=stop)
        self.assertEqual(self.catalog.query()['total'],1)

    def test_remove_and_readd_library_preserves_file_metadata(self):
        path,row=self.scan_file()
        self.catalog.set_labels([row['id']],tags='保留')
        self.catalog.sync_libraries([self.profiles[1]])
        self.assertEqual(self.catalog.query()['total'],0)
        self.catalog.sync_libraries(self.profiles)
        self.catalog.scan()
        self.assertEqual(self.catalog.query(tag='保留')['rows'][0]['id'],row['id'])

    def move_tagged(self,cross_volume=False,apply=True):
        path,row=self.scan_file()
        self.catalog.set_labels([row['id']],tags='重要',favorite=True)
        preview=import_plan(self.profiles[1],[str(path)])
        self.catalog.annotate_plan(preview)
        if cross_volume:
            with patch('core.move_exclusive',side_effect=copy_move):
                record=self.engine.execute(preview)
        else:
            record=self.engine.execute(preview)
        if apply:
            self.catalog.apply_record(record)
        return path,row,record

    def test_known_move_and_undo_preserve_labels_and_scope(self):
        path,row,record=self.move_tagged()
        self.assertEqual(self.catalog.query(library_id='a')['total'],0)
        moved=self.catalog.query(library_id='b')['rows'][0]
        self.assertEqual(moved['id'],row['id'])
        self.assertEqual(moved['tags'],['重要'])
        self.assertEqual(self.engine.undo(record),(1,[]))
        self.catalog.apply_record(record)
        restored=self.catalog.query(library_id='a')['rows'][0]
        self.assertEqual(restored['id'],row['id'])
        self.assertTrue(restored['favorite'])

    def test_cross_volume_move_and_undo_preserve_labels(self):
        path,row,record=self.move_tagged(cross_volume=True)
        with patch('core.move_exclusive',side_effect=copy_move):
            self.assertEqual(self.engine.undo(record),(1,[]))
        self.catalog.apply_record(record)
        restored=self.catalog.query()['rows'][0]
        self.assertEqual(restored['id'],row['id'])
        self.assertEqual(restored['tags'],['重要'])

    def test_move_journal_replay_preserves_labels_after_restart(self):
        path,row,record=self.move_tagged(cross_volume=True,apply=False)
        resumed=Catalog(self.catalog.path)
        resumed.apply_record(Organizer(self.engine.history_dir).history()[0])
        self.assertEqual(resumed.query()['rows'][0]['id'],row['id'])
        self.assertEqual(resumed.query()['rows'][0]['tags'],['重要'])

    def test_scan_race_at_destination_merges_metadata_without_loss(self):
        path,row,record=self.move_tagged(cross_volume=True,apply=False)
        self.catalog.scan()
        discovered=self.catalog.query(library_id='b')['rows'][0]
        self.catalog.set_labels([discovered['id']],tags='新标签')
        self.catalog.apply_record(record)
        result=self.catalog.query(library_id='b')['rows'][0]
        self.assertEqual(result['id'],row['id'])
        self.assertEqual(set(result['tags']),{'重要','新标签'})
        self.assertTrue(result['favorite'])
        self.assertEqual(self.catalog.query(include_missing=True)['total'],1)

    def test_replaying_old_undo_does_not_label_replacement(self):
        path,row,record=self.move_tagged()
        self.engine.undo(record)
        self.catalog.apply_record(record)
        replacement=self.base/'other.txt'
        replacement.write_text('unrelated')
        os.replace(replacement,path)
        self.catalog.scan()
        self.catalog.apply_record(record)
        result=self.catalog.query()['rows'][0]
        self.assertNotEqual(result['id'],row['id'])
        self.assertEqual(result['tags'],[])

    def test_merged_file_ids_are_never_reused_for_another_file(self):
        path,row,record=self.move_tagged(cross_volume=True,apply=False)
        self.catalog.scan()
        temporary_id=self.catalog.query(library_id='b')['rows'][0]['id']
        self.catalog.apply_record(record)
        self.put('新的文件.txt')
        self.catalog.scan()
        fresh=self.catalog.query(text='新的文件')['rows'][0]
        self.assertGreater(fresh['id'],temporary_id)
        with self.assertRaises(ValueError):
            self.catalog.set_labels([temporary_id],tags='过期选择')
        self.assertEqual(self.catalog.query(text='新的文件')['rows'][0]['tags'],[])

    def test_replaying_old_move_does_not_move_metadata_backwards(self):
        path,row,record=self.move_tagged()
        self.engine.undo(record)
        self.catalog.apply_record(record)
        old=copy.deepcopy(record)
        old['items'][0]['status']='moved'
        self.catalog.apply_record(old)
        self.assertEqual(self.catalog.query()['rows'][0]['path'],str(path))

    def test_external_rename_preserves_labels_when_identity_is_available(self):
        path,row=self.scan_file()
        if not row['birth']:
            self.skipTest('文件系统没有可用于区分复用身份的创建时间')
        self.catalog.set_labels([row['id']],tags='跟随')
        renamed=self.first/'新名字.txt'
        path.rename(renamed)
        self.catalog.scan()
        result=self.catalog.query()['rows'][0]
        self.assertEqual(result['id'],row['id'])
        self.assertEqual(result['tags'],['跟随'])

    def test_tag_constraints_are_validated_before_writes(self):
        path,row=self.scan_file()
        with self.assertRaises(ValueError):
            self.catalog.set_labels([row['id']],tags='x'*41)
        with self.assertRaises(ValueError):
            normalized_tags([str(i) for i in range(21)])
        self.assertEqual(self.catalog.tags(),[])


class PreviewTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base=Path(self.temp.name)

    def test_text_preview_is_bounded_and_read_only(self):
        path=self.base/'large.txt'
        path.write_bytes(b'x'*(TEXT_LIMIT+4096))
        before=signature(path)
        result=preview_file(path)
        self.assertEqual(len(result['text']),TEXT_LIMIT)
        self.assertIn('128 KB',result['note'])
        self.assertEqual(signature(path),before)

    def test_utf16_gb18030_and_binary_text(self):
        path=self.base/'text.txt'
        for encoding in ('utf-16','gb18030'):
            path.write_bytes('中文内容'.encode(encoding))
            self.assertIn('中文内容',preview_file(path)['text'])
        path.write_bytes(b'binary\x00data')
        self.assertEqual(preview_file(path)['kind'],'properties')

    def test_image_preview_dimensions_and_source_unchanged(self):
        path=self.base/'image.png'
        Image.new('RGB',(1600,1000),'#6976d5').save(path)
        before=signature(path)
        result=preview_file(path)
        self.assertEqual(result['kind'],'image')
        self.assertTrue(result['image'].startswith(b'\x89PNG'))
        self.assertEqual(signature(path),before)

    def test_unsupported_format_uses_properties(self):
        path=self.base/'document.pdf'
        path.write_bytes(b'%PDF test')
        self.assertEqual(preview_file(path)['kind'],'properties')


if __name__=='__main__':
    unittest.main()
