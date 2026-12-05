"""Managed destinations and deterministic, user-defined classification."""
import os
import re
from datetime import datetime
from pathlib import Path

from core import GROUPS, regular, signature, validate, skip_reason, error_text
from session_state import SessionState

STANDARDS = ['文件类型', '文件名关键词', '修改月份', '扩展名', '组合条件']

TEMPLATES = {
    '学习资料': [{'name': '课程文档', 'match': '扩展名=pdf,doc,docx,ppt,pptx'}, {'name': '课程图片', 'match': '扩展名=jpg,jpeg,png'}],
    '办公票据': [{'name': '合同', 'match': '关键词=合同,协议;扩展名=pdf,doc,docx'}, {'name': '发票', 'match': '关键词=发票,收据'}],
    '项目资料': [{'name': '设计资料', 'match': '关键词=设计,方案'}, {'name': '项目文档', 'match': '扩展名=pdf,doc,docx,md'}],
}


def safe_name(name):
    if not name or name in {'.', '..'} or name != name.strip() or name.endswith('.') or re.search(r'[<>:"/\\|?*\x00-\x1f]', name):
        raise ValueError(f'子文件夹名称无效：{name!r}')
    if name.split('.')[0].upper() in {'CON', 'PRN', 'AUX', 'NUL', *(f'COM{i}' for i in range(1, 10)), *(f'LPT{i}' for i in range(1, 10))}:
        raise ValueError(f'Windows 保留名称：{name}')
    return name


def preset(standard):
    if standard == '文件类型':
        return [{'name': name, 'match': values.replace(' ', ',')} for name, values in GROUPS.items()]
    if standard == '文件名关键词':
        return [{'name': '合同', 'match': '合同,协议'}, {'name': '发票', 'match': '发票,收据'}]
    if standard == '修改月份':
        month = datetime.now().strftime('%Y-%m')
        return [{'name': month, 'match': month}]
    if standard == '组合条件':
        return [dict(row) for row in TEMPLATES['办公票据']]
    return [{'name': 'PDF', 'match': 'pdf'}, {'name': '图片', 'match': 'jpg,png,webp'}]


def check_profile(profile):
    if profile['standard'] not in STANDARDS:
        raise ValueError('请选择分类标准。')
    names = set()
    for row in profile['rules']:
        key = safe_name(row['name']).casefold()
        if key in names:
            raise ValueError('子文件夹名称不能重复。')
        names.add(key)
        terms = split_terms(row['match'])
        if profile['standard'] == '组合条件':
            parse_conditions(row['match'])
        if profile['standard'] == '修改月份' and any(not re.fullmatch(r'\d{4}-(0[1-9]|1[0-2])', t) for t in terms):
            raise ValueError('月份请填写 YYYY-MM，例如 2026-09。')
    fallback = safe_name(profile['fallback'])
    if fallback.casefold() in names:
        raise ValueError('未匹配文件夹需使用单独的名称。')


def split_terms(value):
    return [s.strip().casefold() for s in re.split(r'[,，;；\n]', value) if s.strip()]


def parse_conditions(value):
    conditions = {}
    for segment in re.split(r'[;；\n]', value):
        if not segment.strip():
            continue
        key, separator, raw = segment.partition('=')
        key = key.strip()
        terms = split_terms(raw)
        if not separator or key not in {'关键词', '扩展名', '月份'} or key in conditions or not terms:
            raise ValueError('组合条件格式示例：关键词=合同,协议;扩展名=pdf,docx')
        if key == '月份' and any(not re.fullmatch(r'\d{4}-(0[1-9]|1[0-2])', term) for term in terms):
            raise ValueError('月份请填写 YYYY-MM。')
        conditions[key] = terms
    if not conditions:
        raise ValueError('组合规则至少需要一个条件。')
    return conditions


class Registry:
    def __init__(self, path):
        self.path = Path(path)
        self.store = SessionState(self.path, self.valid_profiles)
        self.profiles = self.store.read([])
        self.warning = self.store.warning

    @staticmethod
    def valid_profiles(profiles):
        if not isinstance(profiles, list):
            return False
        ids, paths = set(), set()
        for profile in profiles:
            if not isinstance(profile, dict) or not all(isinstance(profile.get(k), str) for k in ('id', 'name', 'path', 'standard', 'fallback')):
                return False
            if not profile['id'] or not profile['name'] or not Path(profile['path']).is_absolute():
                return False
            if not isinstance(profile.get('rules'), list) or not all(isinstance(r, dict) and all(isinstance(r.get(k), str) for k in ('name', 'match')) for r in profile['rules']):
                return False
            try:
                check_profile(profile)
            except (ValueError, TypeError, KeyError):
                return False
            key = os.path.normcase(os.path.abspath(profile['path']))
            if profile['id'] in ids or key in paths:
                return False
            ids.add(profile['id'])
            paths.add(key)
        return True

    def save(self, profile):
        check_profile(profile)
        root = Path(profile['path']).expanduser().resolve()
        for other in self.profiles:
            if other['id'] != profile['id'] and Path(other['path']) == root:
                raise ValueError('这个文件夹已经被托管。')
        names = [r['name'] for r in profile['rules']] + [profile['fallback']]
        for name in names:
            validate(root, root / name / '__check__')
            child = root / name
            if child.exists() and not child.is_dir():
                raise ValueError(f'存在同名文件，无法创建子文件夹：{name}')
        root.mkdir(parents=True, exist_ok=True)
        for name in names:
            (root / name).mkdir(exist_ok=True)
        saved = dict(profile, path=str(root))
        updated = [p for p in self.profiles if p['id'] != saved['id']] + [saved]
        self.write(updated)
        return saved

    def write(self, profiles):
        self.store.save(profiles)
        self.profiles = profiles

    def remove(self, profile_id):
        self.write([p for p in self.profiles if p['id'] != profile_id])


def classify(source, profile):
    standard = profile['standard']
    value = source.suffix.lower().lstrip('.') if standard in {'文件类型', '扩展名'} else source.name.casefold()
    if standard == '修改月份':
        value = datetime.fromtimestamp(source.stat().st_mtime).strftime('%Y-%m')
    for rule in profile['rules']:
        terms = split_terms(rule['match'])
        if standard == '组合条件':
            conditions = parse_conditions(rule['match'])
            matched = all(
                any(term in source.name.casefold() for term in values) if key == '关键词' else
                source.suffix.lower().lstrip('.') in [term.lstrip('.') for term in values] if key == '扩展名' else
                datetime.fromtimestamp(source.stat().st_mtime).strftime('%Y-%m') in values
                for key, values in conditions.items())
        elif standard == '文件名关键词':
            matched = any(term in value for term in terms)
        else:
            matched = value in [term.lstrip('.') for term in terms]
        if matched:
            return rule['name'], f'{standard}：{rule["match"]}'
    return profile['fallback'], '未命中规则，使用默认分类'


def category(source, profile):
    return classify(source, profile)[0]


def transfer_plan(profile, folder=None, files=None, recursive=False, extensions='', preserve_tree=False):
    check_profile(profile)
    root = Path(profile['path']).resolve(strict=True)
    if not root.is_dir():
        raise ValueError('托管目标不是文件夹。')
    candidates, skipped_items = [], []
    if folder:
        origin = Path(folder).resolve(strict=True)
        if not origin.is_dir():
            raise ValueError('来源不是文件夹。')
        if origin == root or origin.is_relative_to(root) or root.is_relative_to(origin):
            raise ValueError('批量迁移的来源和目标不能相同或互相包含。请使用原位整理或选择独立文件夹。')
        if recursive:
            def walk_error(error):
                raise error
            for parent, dirs, names in os.walk(origin, followlinks=False, onerror=walk_error):
                kept = [d for d in dirs if not d.startswith('.') and not (Path(parent) / d).is_symlink() and not getattr(Path(parent) / d, 'is_junction', lambda: False)()]
                skipped_items.extend({'source': str(Path(parent) / d), 'reason': '隐藏目录或目录链接，未递归'} for d in dirs if d not in kept)
                dirs[:] = kept
                candidates.extend(Path(parent) / n for n in names)
        else:
            candidates = list(origin.iterdir())
    else:
        candidates = [Path(p).absolute() for p in (files or [])]
    allowed = {t.lstrip('.') for t in split_terms(extensions)}
    rows, reserved, seen = [], set(), set()
    for source in sorted(candidates, key=lambda p: str(p).casefold()):
        if str(source).casefold() in seen:
            continue
        seen.add(str(source).casefold())
        try:
            reason = skip_reason(source, allowed)
            if reason:
                skipped_items.append({'source': str(source), 'reason': reason})
                continue
            source = source.resolve(strict=True)
            destination, match_reason = classify(source, profile)
            dest_dir = root / destination
            if preserve_tree and folder:
                dest_dir = dest_dir / source.parent.relative_to(origin)
            validate(root, dest_dir / source.name)
            if source.parent == dest_dir:
                skipped_items.append({'source': str(source), 'reason': '文件已在正确分类目录中'})
                continue
            target = dest_dir / source.name
            number = 2
            while target.exists() or target.is_symlink() or str(target).casefold() in reserved:
                target = dest_dir / f'{source.stem} ({number}){source.suffix}'
                number += 1
            reserved.add(str(target).casefold())
            sig = signature(source)
            rows.append({'source': str(source), 'source_root': str(origin if folder else source.parent), 'target': str(target), 'signature': sig, 'size': sig[0], 'reason': match_reason, 'conflict': '重名，已编号' if number > 2 else '无'})
        except OSError as exc:
            skipped_items.append({'source': str(source), 'reason': error_text(exc)})
    return {'root': str(root), 'rows': rows, 'skipped': len(skipped_items), 'skipped_items': skipped_items}


def import_plan(profile, paths, recursive=False, extensions='', preserve_tree=False):
    """Combine a mixed Explorer drop into one collision-free transaction."""
    rows, seen, reserved, skipped_items = [], set(), set(), []
    root = Path(profile['path']).resolve(strict=True)
    for raw in paths:
        path = Path(raw).expanduser().absolute()
        if path.is_symlink() or getattr(path, 'is_junction', lambda: False)():
            skipped_items.append({'source': str(path), 'reason': '文件或目录链接，未处理'})
            continue
        if not path.exists():
            raise ValueError(f'路径不存在：{path}')
        part = transfer_plan(profile, folder=str(path) if path.is_dir() else None, files=None if path.is_dir() else [str(path)], recursive=recursive, extensions=extensions, preserve_tree=preserve_tree)
        skipped_items.extend(part.get('skipped_items', []))
        for row in part['rows']:
            key = row['source'].casefold()
            if key in seen:
                continue
            seen.add(key)
            target, source = Path(row['target']), Path(row['source'])
            number = 2
            while target.exists() or target.is_symlink() or str(target).casefold() in reserved:
                target = target.parent / f'{source.stem} ({number}){source.suffix}'
                number += 1
            row['target'] = str(target)
            if number > 2:
                row['conflict'] = '重名，已编号'
            reserved.add(str(target).casefold())
            rows.append(row)
    skipped_items = list({(i['source'].casefold(), i['reason']): i for i in skipped_items}.values())
    return {'root': str(root), 'rows': rows, 'skipped': len(skipped_items), 'skipped_items': skipped_items}
