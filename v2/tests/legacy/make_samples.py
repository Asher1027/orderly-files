"""用 1.4.0 的 Python 代码生成跨版本测试要用的三份样例。

用法（在仓库根目录，1.4.0 的源码就在这里）：
    python v2/tests/legacy/make_samples.py <输出目录>

它在 <输出目录> 下生成三个文件夹，并打印出运行测试前要设置的三个环境变量：
    sample   一次由 1.4.0 完成的整理（history 加 files）      -> GUIXU_LEGACY_SAMPLE
    catalog  1.4.0 建好并打过标签的索引库                       -> GUIXU_LEGACY_CATALOG
    data     完整的 1.4.0 数据目录（布局与 workbench.py 相同）  -> GUIXU_LEGACY_DATA

样例每次都要重新生成：测试会撤销其中的移动、给文件加标签。
脚本只写 <输出目录>，不碰 1.4.0 的真实数据目录。
"""
import sys
from pathlib import Path

project = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(project))
sys.dont_write_bytecode = True

from catalog import Catalog  # noqa: E402
from core import Organizer, plan  # noqa: E402
from managed import Registry, transfer_plan  # noqa: E402
from watcher import WatchScanner, WatchStore  # noqa: E402


def make_sample(root: Path) -> None:
    files = root / 'files'
    files.mkdir(parents=True)
    (files / '报告.pdf').write_text('pdf body', encoding='utf-8')
    (files / 'photo.JPG').write_text('jpg body', encoding='utf-8')
    (files / 'notes.txt').write_text('txt body', encoding='utf-8')
    Organizer(root / 'history').execute(plan(str(files)))


def make_catalog(root: Path) -> None:
    library = root / '资料库'
    library.mkdir(parents=True)
    (library / '合同扫描件.pdf').write_text('pdf body', encoding='utf-8')
    catalog = Catalog(root / 'catalog.sqlite3')
    catalog.sync_libraries([{'id': 'a', 'name': '资料库', 'path': str(library)}])
    catalog.scan()
    row = catalog.query()['rows'][0]
    catalog.set_labels([row['id']], tags='旧版标签', favorite=True)


def make_data(root: Path) -> None:
    data, library, inbox = root / 'GuiyiOrganizer', root / '资料库', root / '下载'
    library.mkdir(parents=True)
    inbox.mkdir()
    profile = {'id': 'one', 'name': '资料库', 'path': str(library), 'standard': '文件类型',
               'rules': [{'name': '文档', 'match': 'pdf,txt'}], 'fallback': '其他'}
    profile = Registry(data / 'managed.json').save(profile)
    WatchStore(data / 'watchers.json').save_watches([{
        'id': 'w1', 'source': str(inbox), 'profile_id': 'one', 'enabled': True, 'new_only': True,
        'baseline': WatchScanner.baseline(inbox), 'excluded': [], 'mode': 'suggest'}])
    (inbox / '合同.pdf').write_text('contract', encoding='utf-8')
    Organizer(data / 'history').execute(transfer_plan(profile, files=[str(inbox / '合同.pdf')]))
    (library / '文档' / '笔记.txt').write_text('notes', encoding='utf-8')
    catalog = Catalog(data / 'catalog.sqlite3')
    catalog.sync_libraries([profile])
    catalog.scan()
    row = [r for r in catalog.query()['rows'] if r['name'] == '笔记.txt'][0]
    catalog.set_labels([row['id']], tags='旧版标签', favorite=True)


if __name__ == '__main__':
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    out = Path(sys.argv[1]).resolve()
    if out.exists() and any(out.iterdir()):
        sys.exit(f'输出目录已存在且不为空：{out}')
    make_sample(out / 'sample')
    make_catalog(out / 'catalog')
    make_data(out / 'data')
    print(f'$env:GUIXU_LEGACY_SAMPLE = "{out / "sample"}"')
    print(f'$env:GUIXU_LEGACY_CATALOG = "{out / "catalog"}"')
    print(f'$env:GUIXU_LEGACY_DATA = "{out / "data"}"')
