"""Local metadata index; file contents and folder structure stay untouched."""
import os
import sqlite3
import time
from contextlib import contextmanager
from pathlib import Path

from core import regular, signature
from task_control import ProcessLock
from watcher import path_key


def identity(stat):
    birth = getattr(stat, 'st_birthtime_ns', stat.st_ctime_ns if os.name == 'nt' else 0)
    return str(stat.st_dev), str(stat.st_ino), birth


def same_identity(row, stat):
    dev, ino, birth = identity(stat)
    return row['device'] == dev and row['inode'] == ino and row['birth'] == birth


def normalized_tags(text):
    parts = text.replace('，', ',').replace('；', ',').replace(';', ',').split(',') if isinstance(text, str) else text
    result = {}
    for part in parts:
        tag = part.strip()
        if tag:
            if len(tag) > 40 or any(ord(c) < 32 for c in tag):
                raise ValueError('每个标签最多 40 个字，不能包含换行。')
            result.setdefault(tag.casefold(), tag)
    if len(result) > 20:
        raise ValueError('每个文件最多设置 20 个标签。')
    return result


class Catalog:
    def __init__(self, path):
        self.path = Path(path)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with self.connection() as db:
            db.execute('PRAGMA journal_mode=WAL')
            db.executescript('''
                CREATE TABLE IF NOT EXISTS libraries (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL,
                    active INTEGER NOT NULL DEFAULT 1, favorite INTEGER NOT NULL DEFAULT 0,
                    scanned REAL, error TEXT NOT NULL DEFAULT '');
                CREATE TABLE IF NOT EXISTS files (
                    id INTEGER PRIMARY KEY, path TEXT NOT NULL, pathkey TEXT UNIQUE,
                    name TEXT NOT NULL, namekey TEXT NOT NULL, extension TEXT NOT NULL,
                    size INTEGER NOT NULL, mtime INTEGER NOT NULL, device TEXT NOT NULL,
                    inode TEXT NOT NULL, birth INTEGER NOT NULL, present INTEGER NOT NULL,
                    favorite INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX IF NOT EXISTS file_identity ON files(device, inode, birth);
                CREATE INDEX IF NOT EXISTS file_name ON files(namekey);
                CREATE INDEX IF NOT EXISTS file_type ON files(extension);
                CREATE TABLE IF NOT EXISTS membership (
                    library_id TEXT NOT NULL, file_id INTEGER NOT NULL, present INTEGER NOT NULL,
                    PRIMARY KEY(library_id, file_id));
                CREATE INDEX IF NOT EXISTS member_file ON membership(file_id);
                CREATE TABLE IF NOT EXISTS tags (
                    file_id INTEGER NOT NULL, tagkey TEXT NOT NULL, tag TEXT NOT NULL,
                    PRIMARY KEY(file_id, tagkey));
                CREATE INDEX IF NOT EXISTS tag_lookup ON tags(tagkey, file_id);
                CREATE TABLE IF NOT EXISTS file_sequence (
                    id INTEGER PRIMARY KEY CHECK(id=1), next_id INTEGER NOT NULL);
            ''')
            db.execute('''INSERT INTO file_sequence VALUES(1,COALESCE((SELECT MAX(id) FROM files),0)+1)
                ON CONFLICT(id) DO UPDATE SET next_id=MAX(next_id,excluded.next_id)''')

    @contextmanager
    def connection(self):
        db = sqlite3.connect(self.path, timeout=30)
        db.row_factory = sqlite3.Row
        try:
            with db:
                yield db
        finally:
            db.close()

    def sync_libraries(self, profiles):
        """Import old managed profiles without creating or moving directories."""
        with self.connection() as db:
            db.execute('UPDATE libraries SET active=0')
            for profile in profiles:
                db.execute('''INSERT INTO libraries(id,name,path) VALUES(?,?,?)
                    ON CONFLICT(id) DO UPDATE SET name=excluded.name,path=excluded.path,active=1''',
                           (profile['id'], profile['name'], profile['path']))

    def libraries(self):
        with self.connection() as db:
            return [dict(row) for row in db.execute('SELECT * FROM libraries WHERE active=1 ORDER BY favorite DESC, name COLLATE NOCASE')]

    def favorite_library(self, library_id, favorite):
        with self.connection() as db:
            db.execute('UPDATE libraries SET favorite=? WHERE id=?', (bool(favorite), library_id))

    def _upsert(self, db, path, stat, forced_id=None):
        key = path_key(path)
        old = db.execute('SELECT * FROM files WHERE pathkey=?', (key,)).fetchone()
        if old and not same_identity(old, stat):
            db.execute('UPDATE files SET pathkey=NULL,present=0 WHERE id=?', (old['id'],))
            db.execute('UPDATE membership SET present=0 WHERE file_id=?', (old['id'],))
            old = None
        if forced_id is not None:
            if old and old['id'] != forced_id:
                # The index may have discovered this same moved file before its
                # journal callback. Merge labels, never discard either set.
                db.execute('INSERT OR IGNORE INTO tags SELECT ?,tagkey,tag FROM tags WHERE file_id=?', (forced_id,old['id']))
                db.execute('UPDATE files SET favorite=MAX(favorite,?) WHERE id=?',(old['favorite'],forced_id))
                db.execute('DELETE FROM membership WHERE file_id=?',(old['id'],))
                db.execute('DELETE FROM tags WHERE file_id=?',(old['id'],))
                db.execute('DELETE FROM files WHERE id=?',(old['id'],))
            old = db.execute('SELECT * FROM files WHERE id=?', (forced_id,)).fetchone()
        if old is None and identity(stat)[2]:
            # External same-volume renames can be recognized only when identity
            # is unambiguous and the previous path has actually disappeared.
            matches = db.execute('SELECT * FROM files WHERE device=? AND inode=? AND birth=?', identity(stat)).fetchall()
            missing = [row for row in matches if not Path(row['path']).exists()]
            if len(matches) == 1 and len(missing) == 1:
                old = missing[0]
        values = (str(path), key, path.name, path.name.casefold(), path.suffix.lstrip('.').casefold(),
                  stat.st_size, stat.st_mtime_ns, *identity(stat), 1)
        if old:
            if path_key(old['path']) != key:
                db.execute('UPDATE membership SET present=0 WHERE file_id=?',(old['id'],))
            db.execute('''UPDATE files SET path=?,pathkey=?,name=?,namekey=?,extension=?,size=?,mtime=?,device=?,inode=?,birth=?,present=? WHERE id=?''', (*values, old['id']))
            return old['id']
        file_id=db.execute('UPDATE file_sequence SET next_id=next_id+1 WHERE id=1 RETURNING next_id-1').fetchone()[0]
        db.execute('''INSERT INTO files(id,path,pathkey,name,namekey,extension,size,mtime,device,inode,birth,present) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)''', (file_id,*values))
        return file_id

    def _link(self, db, file_id, path):
        db.execute('UPDATE membership SET present=0 WHERE file_id=?', (file_id,))
        for library in db.execute('SELECT id,path FROM libraries WHERE active=1').fetchall():
            if path.is_relative_to(Path(library['path'])):
                db.execute('INSERT INTO membership VALUES(?,?,1) ON CONFLICT(library_id,file_id) DO UPDATE SET present=1', (library['id'], file_id))

    def scan(self, library_id=None, stop=None, progress=None):
        with ProcessLock(self.path.with_suffix('.scan.lock')):
            reports = []
            libraries = [lib for lib in self.libraries() if library_id is None or lib['id'] == library_id]
            for library in libraries:
                root = Path(library['path'])
                entries, issues = [], []
                try:
                    if root.is_symlink() or getattr(root, 'is_junction', lambda: False)() or not root.is_dir():
                        raise OSError('资料库不存在、包含链接或磁盘未连接。')
                    def walk_error(exc):
                        issues.append(str(exc))
                    for parent, dirs, names in os.walk(root, followlinks=False, onerror=walk_error):
                        if stop and stop.is_set():
                            return reports
                        dirs[:] = [d for d in dirs if not d.startswith('.') and not (Path(parent)/d).is_symlink() and not getattr(Path(parent)/d,'is_junction',lambda:False)()]
                        for name in names:
                            path = Path(parent)/name
                            if name.startswith('.') or path.suffix.casefold() in {'.tmp','.part','.crdownload'}:
                                continue
                            try:
                                if regular(path):
                                    entries.append((path, path.stat()))
                            except OSError as exc:
                                issues.append(str(exc))
                        if progress:
                            progress(library['name'], len(entries))
                    if stop and stop.is_set():
                        return reports
                    with self.connection() as db:
                        active = db.execute('SELECT path FROM libraries WHERE id=? AND active=1', (library['id'],)).fetchone()
                        if not active or active['path'] != str(root):
                            continue
                        seen = set()
                        for path, observed in entries:
                            if stop and stop.is_set():
                                return reports
                            try:
                                current = path.stat()
                                if not regular(path) or identity(current) != identity(observed):
                                    issues.append('扫描期间文件发生变化：'+str(path))
                                    continue
                                file_id = self._upsert(db, path, current)
                                seen.add(file_id)
                                db.execute('INSERT INTO membership VALUES(?,?,1) ON CONFLICT(library_id,file_id) DO UPDATE SET present=1', (library['id'], file_id))
                            except OSError as exc:
                                issues.append(str(exc))
                        # Partial/offline scans retain previous entries, so an
                        # inaccessible drive cannot erase labels or favorites.
                        if not issues:
                            old_ids = [r[0] for r in db.execute('SELECT file_id FROM membership WHERE library_id=? AND present=1', (library['id'],)) if r[0] not in seen]
                            db.executemany('UPDATE membership SET present=0 WHERE library_id=? AND file_id=?', ((library['id'], i) for i in old_ids))
                            for file_id in old_ids:
                                if not db.execute('SELECT 1 FROM membership WHERE file_id=? AND present=1', (file_id,)).fetchone():
                                    db.execute('UPDATE files SET present=0 WHERE id=?', (file_id,))
                        db.execute('UPDATE libraries SET scanned=?,error=? WHERE id=?', (time.time(), '\n'.join(issues[:5]), library['id']))
                    reports.append({'id':library['id'],'count':len(seen),'errors':issues})
                except OSError as exc:
                    with self.connection() as db:
                        db.execute('UPDATE libraries SET error=? WHERE id=?', (str(exc),library['id']))
                    reports.append({'id':library['id'],'count':0,'errors':[str(exc)]})
            return reports

    def query(self, text='', library_id=None, extension='', tag='', favorites=False, include_missing=False,
              since=None, min_size=None, max_size=None, sort='name', descending=False, limit=200, offset=0):
        conditions = ['EXISTS(SELECT 1 FROM membership m JOIN libraries l ON l.id=m.library_id WHERE m.file_id=f.id AND l.active=1' + ('' if include_missing else ' AND m.present=1') + ')']
        values = []
        if not include_missing:
            conditions.append('f.present=1')
        if library_id:
            conditions.append('EXISTS(SELECT 1 FROM membership m WHERE m.file_id=f.id AND m.library_id=?' + ('' if include_missing else ' AND m.present=1') + ')')
            values.append(library_id)
        if text.strip():
            escaped = text.strip().casefold().replace('\\','\\\\').replace('%','\\%').replace('_','\\_')
            conditions.append("f.namekey LIKE ? ESCAPE '\\'")
            values.append('%'+escaped+'%')
        if extension.strip():
            extensions = [e.strip().lstrip('.').casefold() for e in extension.replace('，',',').split(',') if e.strip()]
            if extensions:
                conditions.append('f.extension IN ('+','.join('?' for _ in extensions)+')')
                values.extend(extensions)
        if tag.strip():
            conditions.append('EXISTS(SELECT 1 FROM tags t WHERE t.file_id=f.id AND t.tagkey=?)')
            values.append(tag.strip().casefold())
        if favorites:
            conditions.append('f.favorite=1')
        for value, column, op in ((since,'mtime','>='),(min_size,'size','>='),(max_size,'size','<=')):
            if value is not None:
                conditions.append(f'f.{column}{op}?')
                values.append(int(value))
        order = {'name':'namekey','size':'size','modified':'mtime','type':'extension'}.get(sort, 'namekey')
        where = ' AND '.join(conditions)
        with self.connection() as db:
            total = db.execute('SELECT COUNT(*) FROM files f WHERE '+where, values).fetchone()[0]
            rows = [dict(row) for row in db.execute('SELECT f.* FROM files f WHERE '+where+' ORDER BY f.'+order+(' DESC' if descending else ' ASC')+',f.id LIMIT ? OFFSET ?', (*values, max(1,min(500,int(limit))),max(0,int(offset))))]
            for row in rows:
                row['tags'] = [r[0] for r in db.execute('SELECT tag FROM tags WHERE file_id=? ORDER BY tagkey',(row['id'],))]
            return {'rows':rows,'total':total}

    def tags(self):
        with self.connection() as db:
            return [r[0] for r in db.execute('''SELECT MIN(t.tag) FROM tags t WHERE EXISTS
                (SELECT 1 FROM membership m JOIN libraries l ON l.id=m.library_id WHERE m.file_id=t.file_id AND l.active=1)
                GROUP BY t.tagkey ORDER BY t.tagkey''')]

    def set_labels(self, file_ids, tags=None, favorite=None):
        labels = normalized_tags(tags) if tags is not None else None
        with self.connection() as db:
            for file_id in file_ids:
                row = db.execute('SELECT * FROM files WHERE id=?', (file_id,)).fetchone()
                if not row:
                    raise ValueError('文件记录不存在，请刷新资料库。')
                path = Path(row['path'])
                if not row['present'] or not regular(path) or not same_identity(row, path.stat()):
                    raise ValueError('文件位置或身份已变化，请刷新后重新选择。')
                if favorite is not None:
                    db.execute('UPDATE files SET favorite=? WHERE id=?',(bool(favorite),file_id))
                if labels is not None:
                    db.execute('DELETE FROM tags WHERE file_id=?',(file_id,))
                    db.executemany('INSERT INTO tags VALUES(?,?,?)', ((file_id,key,label) for key,label in labels.items()))

    def annotate_plan(self, preview):
        with self.connection() as db:
            for item in preview['rows']:
                row = db.execute('SELECT * FROM files WHERE pathkey=?',(path_key(item['source']),)).fetchone()
                try:
                    source = Path(item['source'])
                    if row and regular(source) and same_identity(row,source.stat()) and signature(source)==item['signature']:
                        item['catalog_id'] = row['id']
                except OSError:
                    pass
        return preview

    def apply_record(self, record):
        """Known, successful moves preserve labels, including cross-volume undo."""
        with self.connection() as db:
            for item in record['items']:
                if item['status'] not in {'moved','undone'}:
                    continue
                destination = Path(item['target'] if item['status']=='moved' else item['source'])
                expected_path = item['source'] if item['status']=='moved' else item['target']
                try:
                    if not regular(destination):
                        continue
                    old = db.execute('SELECT * FROM files WHERE id=?',(item.get('catalog_id',-1),)).fetchone()
                    if old and path_key(old['path']) not in {path_key(expected_path),path_key(destination)}:
                        continue
                    if item['status']=='moved' and signature(destination)!=item.get('target_signature'):
                        continue
                    if item['status']=='undone' and signature(destination)!=item.get('restored_signature'):
                        continue
                    if old is None and 'catalog_id' in item:
                        continue
                    file_id = self._upsert(db,destination,destination.stat(),old['id'] if old else None)
                    self._link(db,file_id,destination)
                except OSError:
                    pass
