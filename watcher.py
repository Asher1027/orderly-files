"""Opt-in source-folder monitoring while the desktop app is open."""
import os
import time
from pathlib import Path

from session_state import SessionState


def path_key(path):
    return os.path.normcase(os.path.abspath(path))


class WatchStore(SessionState):
    def __init__(self, path):
        super().__init__(path, self.valid_watches)

    @staticmethod
    def valid_watches(watches):
        if not isinstance(watches, list):
            return False
        ids = set()
        for watch in watches:
            if not isinstance(watch, dict) or not all(isinstance(watch.get(k), str) and watch[k] for k in ('id', 'source', 'profile_id')):
                return False
            if watch['id'] in ids or not Path(watch['source']).is_absolute():
                return False
            ids.add(watch['id'])
            if 'excluded' in watch and (not isinstance(watch['excluded'], list) or not all(isinstance(p, str) for p in watch['excluded'])):
                return False
            if 'baseline' in watch and (not isinstance(watch['baseline'], dict) or not all(isinstance(p, str) and isinstance(sig, list) and len(sig) == 2 and all(isinstance(n, int) for n in sig) for p, sig in watch['baseline'].items())):
                return False
            if any(key in watch and not isinstance(watch[key], bool) for key in ('enabled', 'new_only')):
                return False
            if watch.get('mode', 'auto') not in ('auto', 'suggest'):
                return False
        return True

    def load_watches(self):
        return self.read([])

    def save_watches(self,watches):
        # SessionState's atomic writer accepts any JSON data.
        self.save(watches)


class WatchScanner:
    def __init__(self,settle_seconds=4,retry_seconds=60,clock=time.monotonic):
        self.settle_seconds=settle_seconds
        self.retry_seconds=retry_seconds
        self.clock=clock
        self.observed={}
        self.attempted={}
        self.last_watch = None

    @staticmethod
    def baseline(source):
        result = {}
        with os.scandir(source) as entries:
            for entry in entries:
                if entry.is_file(follow_symlinks=False):
                    stat = entry.stat(follow_symlinks=False)
                    result[path_key(entry.path)] = [stat.st_dev, stat.st_ino]
        return result

    def ready(self,watches):
        """Return at most one configured source and its unchanged, settled files."""
        now=self.clock()
        found=[]
        live=set()
        for watch in watches:
            if not watch.get('enabled',False):
                continue
            source=Path(watch['source'])
            if source.is_symlink() or getattr(source,'is_junction',lambda:False)() or not source.is_dir():
                continue
            candidates=[]
            try:
                entries=list(os.scandir(source))
            except OSError:
                continue
            for entry in entries:
                if entry.name.startswith('.') or Path(entry.name).suffix.lower() in {'.tmp','.part','.crdownload'}:
                    continue
                try:
                    if not entry.is_file(follow_symlinks=False):
                        continue
                    stat=entry.stat(follow_symlinks=False)
                except OSError:
                    continue
                normalized = path_key(entry.path)
                if normalized in watch.get('excluded', []):
                    continue
                if watch.get('new_only') and watch.get('baseline', {}).get(normalized) == [stat.st_dev, stat.st_ino]:
                    continue
                if getattr(stat, 'st_file_attributes', 0) & 0x400:
                    continue
                key=(watch['id'],normalized)
                live.add(key)
                sig=(stat.st_size,stat.st_mtime_ns)
                previous=self.observed.get(key)
                if previous is None or previous[0]!=sig:
                    self.observed[key]=(sig,now)
                    self.attempted.pop(key,None)
                    continue
                last=self.attempted.get(key)
                if now-previous[1]>=self.settle_seconds and (last is None or now-last>=self.retry_seconds):
                    candidates.append(entry.path)
            if candidates:
                found.append((watch,candidates[:50]))
        for key in list(self.observed):
            if key not in live:
                self.observed.pop(key,None)
                self.attempted.pop(key,None)
        if not found:
            return None
        order = [w['id'] for w in watches]
        start = (order.index(self.last_watch) + 1) % len(order) if self.last_watch in order else 0
        ranks = {key: (index - start) % len(order) for index, key in enumerate(order)}
        selected = min(found, key=lambda pair: ranks[pair[0]['id']])
        self.last_watch = selected[0]['id']
        return selected

    def mark_attempted(self,watch,paths):
        now=self.clock()
        for path in paths:
            self.attempted[(watch['id'],path_key(path))]=now
