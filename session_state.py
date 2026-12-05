"""Atomic local configuration with a validated last-good backup."""
import json
import os
import shutil
import uuid
from pathlib import Path


class SessionState:
    def __init__(self, path, validator=None):
        self.path = Path(path)
        self.validator = validator or (lambda value: isinstance(value, dict))
        self.warning = ''

    def read(self, default, validator=None):
        check = validator or self.validator
        self.warning = ''
        for candidate in (self.path, self.path.with_suffix(self.path.suffix + '.bak')):
            try:
                data = json.loads(candidate.read_text(encoding='utf-8'))
                if check and not check(data):
                    raise ValueError('配置结构无效')
                if candidate != self.path:
                    self.warning = f'{self.path.name} 无法读取，已使用上次有效的配置。'
                return data
            except (OSError, ValueError, TypeError, KeyError):
                pass
        if self.path.exists():
            self.warning = f'{self.path.name} 无法读取；原文件保留，请检查数据目录。'
        return default

    def load(self):
        data = self.read({}, lambda value: isinstance(value, dict))
        if not data:
            return {}
        paths = data.get('paths', [])
        data['paths'] = [p for p in paths if isinstance(p, str)] if isinstance(paths, list) else []
        return data

    def save(self, data):
        if self.validator and not self.validator(data):
            raise ValueError('配置结构无效，未保存。')
        self.path.parent.mkdir(parents=True, exist_ok=True)
        token = uuid.uuid4().hex
        tmp = self.path.with_name(self.path.name + '.' + token + '.tmp')
        backup_tmp = tmp.with_suffix('.bak.tmp')
        try:
            with tmp.open('w', encoding='utf-8') as stream:
                json.dump(data, stream, ensure_ascii=False, indent=2)
                stream.flush()
                os.fsync(stream.fileno())
            if self.path.exists():
                try:
                    previous = json.loads(self.path.read_text(encoding='utf-8'))
                    if self.validator and not self.validator(previous):
                        raise ValueError('旧配置无效')
                except (ValueError, TypeError, KeyError):
                    shutil.copy2(self.path, self.path.with_name(self.path.name + '.' + token + '.damaged'))
                else:
                    shutil.copy2(self.path, backup_tmp)
                    backup_tmp.replace(self.path.with_suffix(self.path.suffix + '.bak'))
            tmp.replace(self.path)
        finally:
            tmp.unlink(missing_ok=True)
            backup_tmp.unlink(missing_ok=True)
