"""Reproducible local index check; creates files only in a temporary directory."""
import json
import platform
import statistics
import tempfile
import time
from pathlib import Path

from catalog import Catalog
from managed import preset


def run(count=10000):
    with tempfile.TemporaryDirectory() as temp:
        base=Path(temp)
        library=base/'library'
        library.mkdir()
        for i in range(count):
            folder=library/f'{i//500:02}'
            folder.mkdir(exist_ok=True)
            (folder/f'项目资料_{i:05}.txt').write_text(f'file {i}',encoding='utf-8')
        catalog=Catalog(base/'data'/'catalog.sqlite3')
        profile={'id':'benchmark','name':'性能样例','path':str(library),'standard':'文件类型','rules':preset('文件类型'),'fallback':'其他文件'}
        catalog.sync_libraries([profile])
        started=time.perf_counter()
        catalog.scan()
        scan_seconds=time.perf_counter()-started
        assert catalog.query()['total']==count
        samples=[]
        for i in range(120):
            started=time.perf_counter()
            result=catalog.query(text=f'{(i*73)%count:05}')
            samples.append((time.perf_counter()-started)*1000)
            assert result['total']==1
        report={'files':count,'python':platform.python_version(),'platform':platform.platform(),
                'scan_seconds':round(scan_seconds,3),'queries':len(samples),
                'query_median_ms':round(statistics.median(samples),3),
                'query_p95_ms':round(sorted(samples)[int(len(samples)*.95)-1],3),
                'scope':'本机临时目录中的 10000 个小文本文件；索引已建立后的名称查询，含数据库连接和标签读取。'}
        output=Path(__file__).parent/'build'/'qa'
        output.mkdir(parents=True,exist_ok=True)
        (output/'catalog-benchmark.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
        print(json.dumps(report,ensure_ascii=False))


if __name__=='__main__':
    run()
