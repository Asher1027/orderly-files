import tempfile
import unittest
from pathlib import Path

from core import Organizer
from managed import TEMPLATES, check_profile, import_plan


class SchemeTests(unittest.TestCase):
    def test_combinations_hierarchy_collision_and_undo(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            origin = base / '来源'
            dest = base / '托管'
            (origin / '子目录').mkdir(parents=True)
            (dest / '合同' / '子目录').mkdir(parents=True)
            source = origin / '子目录' / '合同.pdf'
            source.write_text('source', encoding='utf-8')
            existing = dest / '合同' / '子目录' / '合同.pdf'
            existing.write_text('existing', encoding='utf-8')
            other = origin / '子目录' / '合同.txt'
            other.write_text('other', encoding='utf-8')
            profile = {'id': '1', 'name': '托管', 'path': str(dest), 'standard': '组合条件',
                       'rules': [dict(TEMPLATES['办公票据'][0])], 'fallback': '其他'}
            check_profile(profile)
            preview = import_plan(profile, [str(origin)], recursive=True, preserve_tree=True)
            rows = {Path(r['source']).name: r for r in preview['rows']}
            self.assertEqual(Path(rows['合同.pdf']['target']), existing.with_name('合同 (2).pdf'))
            self.assertIn('关键词=合同', rows['合同.pdf']['reason'])
            self.assertEqual(rows['合同.pdf']['conflict'], '重名，已编号')
            self.assertEqual(Path(rows['合同.txt']['target']).parent, dest / '其他' / '子目录')
            engine = Organizer(base / 'history')
            result = engine.execute(preview)
            self.assertEqual(existing.read_text(encoding='utf-8'), 'existing')
            self.assertTrue(Path(rows['合同.pdf']['target']).exists())
            engine.undo(result)
            self.assertTrue(source.exists())
            self.assertTrue(other.exists())
            self.assertEqual(existing.read_text(encoding='utf-8'), 'existing')

    def test_invalid_combination_is_rejected(self):
        profile = {'standard': '组合条件', 'rules': [{'name': '文档', 'match': '关键词=合同;错误=pdf'}], 'fallback': '其他'}
        with self.assertRaises(ValueError):
            check_profile(profile)


if __name__ == '__main__':
    unittest.main()
