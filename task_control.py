"""Cooperative task control and operating-system released process locks."""
import os
import threading
from pathlib import Path


class TaskCancelled(Exception):
    pass


class TaskControl:
    def __init__(self):
        self._running = threading.Event()
        self._running.set()
        self._cancelled = threading.Event()

    @property
    def paused(self):
        return not self._running.is_set() and not self._cancelled.is_set()

    @property
    def cancelled(self):
        return self._cancelled.is_set()

    def pause(self):
        self._running.clear()

    def resume(self):
        self._running.set()

    def cancel(self):
        self._cancelled.set()
        self._running.set()

    def checkpoint(self):
        self._running.wait()
        if self.cancelled:
            raise TaskCancelled()


class ProcessLock:
    def __init__(self, path):
        self.path = Path(path)
        self.stream = None

    def acquire(self):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        stream = self.path.open('a+b')
        try:
            stream.seek(0, os.SEEK_END)
            if stream.tell() == 0:
                stream.write(b'0')
                stream.flush()
            stream.seek(0)
            if os.name == 'nt':
                import msvcrt
                msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(stream, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as exc:
            stream.close()
            raise ValueError('归序正在使用这个数据目录，请切换到已打开的窗口。') from exc
        self.stream = stream
        return self

    def release(self):
        if self.stream:
            self.stream.close()
            self.stream = None

    def __enter__(self):
        return self.acquire()

    def __exit__(self, *args):
        self.release()
