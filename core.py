"""Local file organization with exclusive moves and persistent undo journals."""
from __future__ import annotations

import ctypes
import os
import stat
import uuid
import errno
import hashlib
import shutil
from contextvars import ContextVar
from datetime import datetime
from pathlib import Path
from history_store import HistoryStore
from task_control import ProcessLock, TaskCancelled

TRANSFER = ContextVar('guixu_transfer', default=None)

GROUPS = {
    '图片': 'jpg jpeg png gif webp bmp svg ico heic tif tiff avif',
    '文档': 'pdf doc docx txt md rtf odt epub typ tex',
    '表格': 'xls xlsx csv tsv ods',
    '演示文稿': 'ppt pptx odp',
    '视频': 'mp4 mov avi mkv webm wmv m4v',
    '音频': 'mp3 wav flac aac m4a ogg opus',
    '压缩包': 'zip rar 7z tar gz bz2 xz',
    '代码': 'py js ts jsx tsx html css json yaml yml toml ipynb c cpp h java rs go sql',
    '安装程序': 'exe msi msix appx',
}
EXTENSIONS = {ext: group for group, values in GROUPS.items() for ext in values.split()}


def signature(path: Path) -> list[int]:
    s = path.stat()
    return [s.st_size, s.st_mtime_ns, s.st_dev, s.st_ino]


def regular(path: Path) -> bool:
    s = path.lstat()
    return stat.S_ISREG(s.st_mode) and not (getattr(s, 'st_file_attributes', 0) & 0x400)


def skip_reason(source, allowed=()):
    if source.is_symlink() or getattr(source, 'is_junction', lambda: False)():
        return '文件或目录链接，未处理'
    if not regular(source):
        return '子文件夹或非普通文件，未处理'
    if source.name.startswith('.'):
        return '隐藏名称，未处理'
    if source.suffix.lower() in {'.tmp', '.part', '.crdownload'}:
        return '临时或未下载完成的文件'
    if allowed and source.suffix.lower().lstrip('.') not in allowed:
        return '不符合扩展名筛选'
    return ''


def error_text(exc):
    code = getattr(exc, 'winerror', None)
    if code in (32, 33):
        return '文件正被其他程序使用，关闭后重试。'
    if code == 5 or isinstance(exc, PermissionError):
        return '没有访问权限，或文件正被占用，请检查后重试。'
    if code in (80, 183) or isinstance(exc, FileExistsError):
        return '目标位置已有同名文件，未覆盖。请重新预览或处理同名文件。'
    if code in (2, 3) or isinstance(exc, FileNotFoundError):
        return '文件或文件夹已不存在，请检查路径或磁盘连接。'
    if code == 112 or getattr(exc, 'errno', None) == errno.ENOSPC:
        return '目标磁盘空间不足，清理空间后重试。'
    return str(exc)


def plan(folder: str, mode: str = 'type', extensions: str = '') -> dict:
    root = Path(folder).expanduser().resolve(strict=True)
    if not root.is_dir():
        raise ValueError('请选择一个文件夹。')
    allowed = {v.strip().lower().lstrip('.') for v in extensions.replace('，', ',').split(',') if v.strip()}
    rows, skipped_items, reserved = [], [], set()
    for source in sorted(root.iterdir(), key=lambda p: p.name.lower()):
        try:
            reason = skip_reason(source, allowed)
            if reason:
                skipped_items.append({'source': str(source), 'reason': reason})
                continue
            ext = source.suffix.lower().lstrip('.')
            fingerprint = signature(source)
            month = datetime.fromtimestamp(source.stat().st_mtime).strftime('%Y-%m')
            group = EXTENSIONS.get(ext, '其他文件' if ext else '无扩展名')
            category = Path(month) if mode == 'date' else Path(group)
            if mode == 'type_date':
                category /= month
            target = root / category / source.name
            number = 2
            while target.exists() or target.is_symlink() or str(target).casefold() in reserved:
                target = root / category / f'{source.stem} ({number}){source.suffix}'
                number += 1
            reserved.add(str(target).casefold())
            rows.append({'source': str(source), 'target': str(target), 'signature': fingerprint, 'size': fingerprint[0]})
        except OSError as exc:
            skipped_items.append({'source': str(source), 'reason': error_text(exc)})
    return {'root': str(root), 'rows': rows, 'skipped': len(skipped_items), 'skipped_items': skipped_items}


def validate(root: Path, path: Path) -> None:
    if root.resolve() != root or root.is_symlink() or getattr(root, 'is_junction', lambda: False)():
        raise ValueError('文件夹路径已变化或包含链接。')
    if not path.resolve().is_relative_to(root):
        raise ValueError('目标路径超出选定文件夹。')
    for parent in [path.parent, *path.parent.parents]:
        if parent == root:
            break
        if parent.is_symlink() or (parent.exists() and getattr(parent, 'is_junction', lambda: False)()):
            raise ValueError('分类目录包含链接，已停止该操作。')


def rename_exclusive(source: Path, target: Path) -> None:
    # Windows MoveFileW refuses to replace an existing file, even after preview.
    if os.name == 'nt':
        move = ctypes.WinDLL('kernel32', use_last_error=True).MoveFileW
        move.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p]
        move.restype = ctypes.c_int
        if not move(str(source), str(target)):
            error = ctypes.get_last_error()
            if error == 17:
                raise OSError(errno.EXDEV, 'Different volumes')
            raise ctypes.WinError(error)
    else:
        os.link(source, target)
        source.unlink()


def move_exclusive(source: Path, target: Path) -> None:
    try:
        rename_exclusive(source, target)
    except OSError as exc:
        if exc.errno != errno.EXDEV:
            raise
        copy_move(source, target)


def digest(path: Path) -> str:
    context = TRANSFER.get()
    total, completed = path.stat().st_size, 0
    hasher = hashlib.sha256()
    with path.open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            hasher.update(block)
            completed += len(block)
            if context and context.get('phase'):
                context['phase']('校验', completed, total, path.name)
    return hasher.hexdigest()


def copy_move(source: Path, target: Path) -> None:
    before = signature(source)
    context = TRANSFER.get()
    token = context['token'] if context else uuid.uuid4().hex
    temporary = target.parent / f'.guixu-{token}.part'
    created, published = False, False
    try:
        if target.exists() or target.is_symlink():
            raise FileExistsError(str(target))
        if context:
            context['journal']('copying', str(temporary))
        with source.open('rb') as src, temporary.open('xb') as dst:
            created = True
            # copyfileobj is retained as a hook for filesystem failure tests.
            class ProgressWriter:
                completed = 0

                def write(self, block):
                    result = dst.write(block)
                    self.completed += result
                    if context and context.get('phase'):
                        context['phase']('复制', self.completed, before[0], source.name)
                    return result

            shutil.copyfileobj(src, ProgressWriter(), 1024 * 1024)
            dst.flush()
            os.fsync(dst.fileno())
        if signature(source) != before or digest(source) != digest(temporary):
            raise ValueError('复制期间源文件发生变化，已保留源文件。')
        shutil.copystat(source, temporary)
        if context:
            context['journal']('verified', str(temporary))
        rename_exclusive(temporary, target)
        published = True
        if context:
            context['journal']('published', str(temporary))
        if signature(source) != before:
            raise ValueError('复制期间源文件发生变化，两处文件均保留，请核对。')
        source.unlink()
        if context:
            context['journal']('source_removed', str(temporary))
    except Exception:
        if created and not published:
            temporary.unlink(missing_ok=True)
        # A published copy is retained if removing the source or saving the
        # journal fails. Recovery will inspect both locations; never lose data.
        raise


class Organizer:
    def __init__(self, history_dir: Path):
        self.history_dir = history_dir
        history_dir.mkdir(parents=True, exist_ok=True)
        self.store = HistoryStore(history_dir)
        self.active_id = None

    def save(self, record: dict, item_index=None) -> None:
        self.store.save(record, item_index)

    def history(self) -> list[dict]:
        return self.store.history()

    @staticmethod
    def task_status(record):
        states = {i['status'] for i in record['items']}
        if states & {'pending', 'restoring', 'queued'}:
            return 'interrupted'
        if 'needs_attention' in states:
            return 'needs_attention'
        if 'cancelled' in states:
            return 'cancelled'
        if 'failed' in states:
            return 'partial' if states & {'moved', 'undone'} else 'failed'
        return 'undone' if states and states == {'undone'} else 'completed'

    def transfer_context(self, record, index, phase):
        item = record['items'][index]
        token = uuid.uuid4().hex
        item['transfer_token'] = token

        def journal(stage, temporary):
            item.update(stage=stage, temporary=temporary)
            self.save(record, index)

        return {'token': token, 'journal': journal, 'phase': phase}

    def execute(self, preview: dict, progress=None, control=None, phase=None) -> dict:
        with ProcessLock(self.history_dir / 'operation.lock'):
            try:
                return self._execute(preview, progress, control, phase)
            finally:
                self.active_id = None

    def _execute(self, preview, progress, control, phase):
        root = Path(preview['root'])
        record = {'id': uuid.uuid4().hex, 'time': datetime.now().isoformat(timespec='seconds'), 'root': str(root),
                  'status': 'running', 'skipped_items': preview.get('skipped_items', []),
                  'items': [dict(row, status='queued', error='') for row in preview['rows']]}
        if preview.get('retry_of'):
            record['retry_of'] = preview['retry_of']
        self.active_id = record['id']
        self.save(record)
        total = len(record['items'])
        for index, item in enumerate(record['items']):
            if control:
                try:
                    control.checkpoint()
                except TaskCancelled:
                    for remaining in record['items'][index:]:
                        remaining.update(status='cancelled', error='用户取消，尚未处理。')
                    break
            if progress:
                progress(index, total, Path(item['source']).name)
            item['status'] = 'pending'
            # Journal before moving so an interruption can be recovered.
            self.save(record, index)
            context_token = TRANSFER.set(self.transfer_context(record, index, phase))
            try:
                source, target = Path(item['source']), Path(item['target'])
                validate(Path(item.get('source_root', str(root))), source)
                validate(root, target)
                if not regular(source) or signature(source) != item['signature']:
                    raise ValueError('文件在预览后发生变化，请重新预览。')
                item['digest'] = digest(source)
                if signature(source) != item['signature']:
                    raise ValueError('读取期间文件发生变化，请重新预览。')
                item['stage'] = 'moving'
                self.save(record, index)
                target.parent.mkdir(parents=True, exist_ok=True)
                validate(root, target)
                move_exclusive(source, target)
                item['target_signature'] = signature(target)
                item['status'] = 'moved'
                item['stage'] = 'done'
            except (OSError, ValueError) as exc:
                if not source.exists() and target.exists():
                    state = 'pending'
                elif source.exists() and target.exists() and item.get('stage') in {'published', 'source_removed'}:
                    state = 'needs_attention'
                else:
                    state = 'failed'
                item.update(status=state, error=error_text(exc))
                if state == 'needs_attention':
                    item['recovery_state'] = 'pending'
            finally:
                TRANSFER.reset(context_token)
            self.save(record, index)
            if progress:
                progress(index + 1, total, Path(item['source']).name)
        record['status'] = self.task_status(record)
        self.save(record)
        return record

    def undo(self, record: dict, indices=None, before_restore=None, control=None, phase=None) -> tuple[int, list[str]]:
        with ProcessLock(self.history_dir / 'operation.lock'):
            self.active_id = record['id']
            try:
                return self._undo(record, indices, before_restore, control, phase)
            finally:
                self.active_id = None

    def _undo(self, record, indices, before_restore, control, phase):
        restored, errors = 0, []
        root = Path(record['root'])
        for index in reversed(range(len(record['items']))):
            if indices is not None and index not in indices:
                continue
            item = record['items'][index]
            if item['status'] not in {'moved', 'pending'}:
                continue
            if control:
                try:
                    control.checkpoint()
                except TaskCancelled:
                    errors.append('已停止恢复，其余文件保留在当前位置。')
                    break
            source, target = Path(item['source']), Path(item['target'])
            context_token = TRANSFER.set(self.transfer_context(record, index, phase))
            try:
                validate(Path(item.get('source_root', str(root))), source)
                validate(root, target)
                if item['status'] == 'pending' and source.exists() and not target.exists():
                    item['status'] = 'cancelled'
                    self.save(record, index)
                    continue
                expected = item.get('target_signature', item['signature'])
                matches = regular(target) and signature(target) == expected
                if item['status'] == 'pending' and item.get('digest') and not source.exists():
                    matches = regular(target) and digest(target) == item['digest']
                if not matches or (item.get('digest') and digest(target) != item['digest']):
                    raise ValueError('整理后的文件已变化，未自动恢复。')
                if source.exists() or source.is_symlink():
                    raise FileExistsError(str(source))
                source.parent.mkdir(parents=True, exist_ok=True)
                if before_restore:
                    before_restore(source)
                item.update(status='restoring', stage='restoring')
                self.save(record, index)
                move_exclusive(target, source)
                item['restored_signature'] = signature(source)
                item['status'] = 'undone'
                restored += 1
                self.save(record, index)
            except (OSError, ValueError) as exc:
                if item['status'] == 'restoring' and target.exists() and not source.exists():
                    item['status'] = 'moved'
                item['error'] = error_text(exc)
                self.save(record, index)
                errors.append(f'{source.name}：{error_text(exc)}')
            finally:
                TRANSFER.reset(context_token)
        record['status'] = self.task_status(record)
        self.save(record)
        return restored, errors

    def retry_plan(self, record, indices=None):
        rows = []
        for index, item in enumerate(record['items']):
            if (indices is None or index in indices) and item['status'] in {'failed', 'cancelled', 'queued'}:
                rows.append({k: item[k] for k in ('source', 'target', 'signature', 'size', 'source_root') if k in item})
        return {'root': record['root'], 'rows': rows, 'skipped': 0, 'skipped_items': [], 'retry_of': record['id']}

    def recover(self):
        """Reconcile journals with disk; ambiguous copies always need review."""
        reports = []
        with ProcessLock(self.history_dir / 'operation.lock'):
            for record in self.history():
                changed = False
                for index, item in enumerate(record['items']):
                    state = item['status']
                    if state not in {'pending', 'queued', 'restoring', 'needs_attention'}:
                        continue
                    state = item.get('recovery_state', 'pending') if state == 'needs_attention' else state
                    item['recovery_state'] = state
                    changed = True
                    source, target = Path(item['source']), Path(item['target'])
                    try:
                        validate(Path(item.get('source_root', str(record['root']))), source)
                        validate(Path(record['root']), target)
                        if state == 'queued':
                            item.update(status='cancelled', error='上次退出时尚未处理，可重试。')
                        elif state == 'restoring' and source.exists() and not target.exists() and regular(source) and item.get('digest') and digest(source) == item['digest']:
                            item.update(status='undone', restored_signature=signature(source), error='已核对中断的恢复操作。')
                        elif state != 'restoring' and not source.exists() and regular(target) and item.get('digest') and digest(target) == item['digest']:
                            item.update(status='moved', target_signature=signature(target), error='已核对中断的迁移操作。')
                        elif source.exists() and not target.exists() and regular(source) and signature(source) == item['signature']:
                            temporary = Path(item.get('temporary', ''))
                            expected = f'.guixu-{item.get("transfer_token", "")}.part'
                            if temporary.name == expected and temporary.parent == target.parent and temporary.exists() and regular(temporary):
                                validate(Path(record['root']), temporary)
                                temporary.unlink()
                            item.update(status='failed', error='上次操作中断，源文件保留，可重试。')
                        elif state == 'restoring' and target.exists() and not source.exists() and regular(target) and item.get('digest') and digest(target) == item['digest']:
                            temporary = Path(item.get('temporary', ''))
                            expected = f'.guixu-{item.get("transfer_token", "")}.part'
                            if temporary.name == expected and temporary.parent == source.parent and temporary.exists() and regular(temporary):
                                validate(Path(item.get('source_root', record['root'])), temporary)
                                temporary.unlink()
                            item.update(status='moved', error='恢复操作中断，归档文件保留，可再次撤销。')
                        else:
                            item.update(status='needs_attention', error='上次操作中断，位置或内容需要核对；现有文件均保留。')
                    except (OSError, ValueError) as exc:
                        item.update(status='needs_attention', error='中断检查未完成：' + error_text(exc))
                    if item['status'] != 'needs_attention':
                        item.pop('recovery_state', None)
                    self.save(record, index)
                if changed:
                    record['status'] = self.task_status(record)
                    self.save(record)
                    reports.append(record)
        return reports
