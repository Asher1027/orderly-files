"""Per-file durable journals, with read-only import of legacy JSON history."""
import json
import sqlite3
from contextlib import contextmanager
from pathlib import Path


class HistoryStore:
    def __init__(self, folder):
        self.folder = Path(folder)
        self.folder.mkdir(parents=True, exist_ok=True)
        self.path = self.folder / 'history.sqlite3'
        self.warnings = []
        with self.connection() as db:
            db.execute('PRAGMA journal_mode=WAL')
            db.execute('CREATE TABLE IF NOT EXISTS tasks (id TEXT PRIMARY KEY, time TEXT NOT NULL, data TEXT NOT NULL)')
            db.execute('CREATE TABLE IF NOT EXISTS items (task_id TEXT NOT NULL, ordinal INTEGER NOT NULL, data TEXT NOT NULL, PRIMARY KEY(task_id, ordinal))')
        for path in self.folder.glob('*.json'):
            try:
                record = json.loads(path.read_text(encoding='utf-8'))
                if not self.valid(record):
                    raise ValueError('记录结构无效')
                with self.connection() as db:
                    if db.execute('SELECT 1 FROM tasks WHERE id=?', (record['id'],)).fetchone():
                        continue
                self.save(record)
            except (OSError, ValueError, TypeError, KeyError) as exc:
                self.warnings.append(f'{path.name} 未导入：{exc}')

    @staticmethod
    def valid(record):
        return (isinstance(record, dict) and all(isinstance(record.get(k), str) for k in ('id', 'time', 'root'))
                and isinstance(record.get('items'), list)
                and all(isinstance(i, dict) and all(isinstance(i.get(k), str) for k in ('source', 'target', 'status'))
                        and isinstance(i.get('signature'), list) and len(i['signature']) == 4 for i in record['items']))

    @contextmanager
    def connection(self):
        db = sqlite3.connect(self.path, timeout=10)
        try:
            db.execute('PRAGMA synchronous=FULL')
            with db:
                yield db
        finally:
            db.close()

    def save(self, record, item_index=None):
        meta = {k: v for k, v in record.items() if k != 'items'}
        with self.connection() as db:
            if item_index is None:
                db.execute('INSERT INTO tasks VALUES (?, ?, ?) ON CONFLICT(id) DO UPDATE SET time=excluded.time,data=excluded.data',
                           (record['id'], record['time'], json.dumps(meta, ensure_ascii=False)))
                db.execute('DELETE FROM items WHERE task_id=? AND ordinal>=?', (record['id'], len(record['items'])))
            entries = enumerate(record['items']) if item_index is None else [(item_index, record['items'][item_index])]
            db.executemany('INSERT INTO items VALUES (?, ?, ?) ON CONFLICT(task_id,ordinal) DO UPDATE SET data=excluded.data',
                           ((record['id'], n, json.dumps(item, ensure_ascii=False)) for n, item in entries))

    def history(self):
        with self.connection() as db:
            records = []
            for task_id, data in db.execute('SELECT id,data FROM tasks ORDER BY time DESC, rowid DESC'):
                record = json.loads(data)
                record['items'] = [json.loads(row[0]) for row in db.execute('SELECT data FROM items WHERE task_id=? ORDER BY ordinal', (task_id,))]
                records.append(record)
            return records
