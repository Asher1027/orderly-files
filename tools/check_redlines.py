#!/usr/bin/env python3
"""Guixu deterministic redline checker (R00..R09, Fail-Closed).

Usage:
    python -X utf8 tools/check_redlines.py [--root PATH] [--skip-git] [--release-ready] [--json]
    python -X utf8 tools/check_redlines.py --refresh-readonly-baseline
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from dataclasses import asdict, dataclass
from pathlib import Path

REQUIRED_PATHS = [
    "v2/Guixu.slnx",
    "v2/Directory.Build.props",
    "v2/src/Guixu.Core/Guixu.Core.csproj",
    "v2/src/Guixu.Ipc/Guixu.Ipc.csproj",
    "v2/src/Guixu.Agent/Guixu.Agent.csproj",
    "v2/src/Guixu.App/Guixu.App.csproj",
    "v2/src/Guixu.PreviewHost/Guixu.PreviewHost.csproj",
    "v2/tests/Guixu.Core.Tests/Guixu.Core.Tests.csproj",
]

STRICT_READONLY_PREFIXES = ("vendor/", "third_party/")
TRACKED_READONLY_PREFIXES = ("release/", "软著材料/")
BASELINE_FILE = "tools/readonly_baseline.json"
HASHED_READONLY_DIRS = ("软著材料",)
INVENTORY_READONLY_DIRS = ("release",)

AOT_COMPAT_CSPROJS = (
    "v2/src/Guixu.Core/Guixu.Core.csproj",
    "v2/src/Guixu.Ipc/Guixu.Ipc.csproj",
)
PUBLISH_AOT_CSPROJS = (
    "v2/src/Guixu.Agent/Guixu.Agent.csproj",
    "v2/src/Guixu.PreviewHost/Guixu.PreviewHost.csproj",
)
AOT_SRC_DIRS = (
    "v2/src/Guixu.Core",
    "v2/src/Guixu.Ipc",
    "v2/src/Guixu.Agent",
    "v2/src/Guixu.PreviewHost",
)
NO_CONSOLE_DIRS = (
    "v2/src/Guixu.Core",
    "v2/src/Guixu.Ipc",
    "v2/src/Guixu.App",
)
USER_FILE_OP_FILES = (
    "v2/src/Guixu.Core/FileOps.cs",
    "v2/src/Guixu.Core/OperationEngine.cs",
    "v2/src/Guixu.Core/Organizer.cs",
    "v2/src/Guixu.Core/AutomationEngine.cs",
    "v2/src/Guixu.Core/BatchRename.cs",
    "v2/src/Guixu.Core/DuplicateScanner.cs",
    "v2/src/Guixu.Core/RecycleArea.cs",
)
RELEASE_VERSION_CSPROJS = (
    "v2/src/Guixu.App/Guixu.App.csproj",
    "v2/src/Guixu.Agent/Guixu.Agent.csproj",
    "v2/src/Guixu.PreviewHost/Guixu.PreviewHost.csproj",
)
IGNORED_DIR_NAMES = {"bin", "obj", "artifacts", "TestResults", ".git", "__pycache__"}

AOT_CONTEXT_RE = re.compile(r"^(?:GuixuJson|IpcJson|PreviewHostJson)\.[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*$")
JSON_TYPE_INFO_DECL_RE = re.compile(r"\bJson(?:TypeInfo|SerializerContext)\s*(?:<[^>]+>)?\s+([A-Za-z_]\w*)")
CS_COMMENT_TOKEN_RE = re.compile(
    r'(?P<raw>\$*(?P<q>"{3,})[\s\S]*?(?P=q))'
    r'|(?P<verb>(?:\$@|@\$|@)"(?:""|[^"])*")'
    r'|(?P<str>\$?"(?:\\.|[^"\\])*")'
    r"|(?P<chr>'(?:\\.|[^'\\])*')"
    r"|(?P<line>//[^\n]*)"
    r"|(?P<block>/\*[\s\S]*?\*/)"
)


@dataclass
class Finding:
    rule: str
    severity: str  # "FAIL" | "WARN"
    path: str
    line: int
    message: str


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig", errors="replace")


def rel_posix(path: Path, root: Path) -> str:
    return path.relative_to(root).as_posix()


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def iter_cs_files(root: Path, subdirs: tuple[str, ...]) -> list[Path]:
    files: list[Path] = []
    for sub in subdirs:
        base = root / sub
        if not base.is_dir():
            continue
        for p in sorted(base.rglob("*.cs")):
            if any(part in IGNORED_DIR_NAMES for part in p.relative_to(base).parts[:-1]):
                continue
            files.append(p)
    return files


def advance_cs_string(code: str, i: int) -> int | None:
    """If a C# string/char literal starts at i, return index right after it; else None."""
    n = len(code)
    ch = code[i]

    # Raw string literal: optional $ prefix(es) followed by >= 3 quotes
    if ch == "$" or (ch == '"' and code[i : i + 3] == '"""'):
        j = i
        while j < n and code[j] == "$":
            j += 1
        if j < n and code[j : j + 3] == '"""':
            q = 0
            while j + q < n and code[j + q] == '"':
                q += 1
            delim = '"' * q
            end = code.find(delim, j + q)
            return n if end == -1 else end + q

    # Verbatim or verbatim-interpolated string: @", $@", @$"
    verb_start = None
    if code[i : i + 2] == '@"':
        verb_start = i + 2
    elif code[i : i + 3] in ('$@"', '@$"'):
        verb_start = i + 3
    if verb_start is not None:
        j = verb_start
        while j < n:
            if code[j] == '"':
                if j + 1 < n and code[j + 1] == '"':
                    j += 2
                    continue
                return j + 1
            j += 1
        return n

    # Regular or interpolated string: ", $"
    reg_start = None
    if ch == '"':
        reg_start = i + 1
    elif code[i : i + 2] == '$"':
        reg_start = i + 2
    if reg_start is not None:
        j = reg_start
        while j < n:
            c = code[j]
            if c == "\\" and j + 1 < n:
                j += 2
                continue
            j += 1
            if c == '"':
                return j
        return n

    # Char literal: '...'
    if ch == "'":
        j = i + 1
        while j < n:
            c = code[j]
            if c == "\\" and j + 1 < n:
                j += 2
                continue
            j += 1
            if c == "'":
                return j
        return n

    return None


def strip_cs_comments(code: str) -> str:
    """Replace C# comments with spaces while preserving line numbers and all string forms."""
    def _repl(m: re.Match[str]) -> str:
        kind = m.lastgroup
        if kind == "line":
            return ""
        if kind == "block":
            return " " + "\n" * m.group(0).count("\n")
        return m.group(0)

    return CS_COMMENT_TOKEN_RE.sub(_repl, code)


def line_of(text: str, pos: int) -> int:
    return text.count("\n", 0, pos) + 1


def extract_paren_body(text: str, open_idx: int) -> str:
    """Return substring inside balanced (...) starting at open_idx, respecting C# strings."""
    depth = 0
    n = len(text)
    i = open_idx
    while i < n:
        end_str = advance_cs_string(text, i)
        if end_str is not None:
            i = end_str
            continue
        c = text[i]
        if c == "(":
            depth += 1
        elif c == ")":
            depth -= 1
            if depth == 0:
                return text[open_idx + 1 : i]
        i += 1
    return text[open_idx + 1 :]


def split_top_level_args(body: str) -> list[str]:
    """Split C# call argument string on top-level commas."""
    args: list[str] = []
    n = len(body)
    start = 0
    i = 0
    paren = bracket = brace = 0
    while i < n:
        end_str = advance_cs_string(body, i)
        if end_str is not None:
            i = end_str
            continue
        c = body[i]
        if c == "(":
            paren += 1
        elif c == ")":
            paren = max(0, paren - 1)
        elif c == "[":
            bracket += 1
        elif c == "]":
            bracket = max(0, bracket - 1)
        elif c == "{":
            brace += 1
        elif c == "}":
            brace = max(0, brace - 1)
        elif c == "," and paren == 0 and bracket == 0 and brace == 0:
            args.append(body[start:i].strip())
            start = i + 1
        i += 1
    tail = body[start:].strip()
    if tail or args:
        args.append(tail)
    return [a for a in args if a != ""]


def xml_local_tag(tag: str) -> str:
    return tag.rsplit("}", 1)[-1] if "}" in tag else tag


def compute_readonly_baseline(root: Path) -> dict:
    hashed: dict[str, dict[str, dict[str, object]]] = {}
    for rel_dir in HASHED_READONLY_DIRS:
        base = root / rel_dir
        entries: dict[str, dict[str, object]] = {}
        if base.is_dir():
            for p in sorted(base.rglob("*")):
                if p.is_file():
                    entries[p.relative_to(base).as_posix()] = {
                        "size": p.stat().st_size,
                        "sha256": sha256_file(p),
                    }
        hashed[rel_dir] = entries

    inventory: dict[str, dict[str, object]] = {}
    for rel_dir in INVENTORY_READONLY_DIRS:
        base = root / rel_dir
        if not base.is_dir():
            inventory[rel_dir] = {"exists": False}
            continue
        top_entries = sorted(p.name for p in base.iterdir())
        file_lines: list[str] = []
        total_bytes = 0
        key_hashes: dict[str, str] = {}
        for dirpath, dirnames, filenames in os.walk(base):
            dirnames.sort()
            filenames.sort()
            dp = Path(dirpath)
            for fn in filenames:
                fp = dp / fn
                rel_p = fp.relative_to(base).as_posix()
                sz = fp.stat().st_size
                total_bytes += sz
                file_lines.append(f"{rel_p}\t{sz}\n")
                if rel_p.count("/") <= 1 and (fn == "SHA256.json" or fn.endswith(".txt")):
                    key_hashes[rel_p] = sha256_file(fp)
        file_lines.sort()
        manifest_hash = hashlib.sha256("".join(file_lines).encode("utf-8")).hexdigest()
        inventory[rel_dir] = {
            "exists": True,
            "top_entries": top_entries,
            "file_count": len(file_lines),
            "total_bytes": total_bytes,
            "manifest_sha256": manifest_hash,
            "key_files_sha256": key_hashes,
        }

    return {"schema": 1, "hashed_dirs": hashed, "inventory_dirs": inventory}


def verify_readonly_baseline(root: Path, skip_git: bool, findings: list[Finding]) -> None:
    baseline_path = root / BASELINE_FILE
    if not baseline_path.is_file():
        if not skip_git:
            findings.append(
                Finding("R01", "FAIL", BASELINE_FILE, 0, "Missing tools/readonly_baseline.json (run --refresh-readonly-baseline intentionally)")
            )
        return
    try:
        expected = json.loads(read_text(baseline_path))
    except json.JSONDecodeError as exc:
        findings.append(Finding("R01", "FAIL", BASELINE_FILE, 1, f"Corrupt readonly baseline JSON: {exc}"))
        return

    actual = compute_readonly_baseline(root)
    for rel_dir, exp_files in expected.get("hashed_dirs", {}).items():
        act_files = actual["hashed_dirs"].get(rel_dir, {})
        if exp_files != act_files:
            added = sorted(set(act_files) - set(exp_files))
            removed = sorted(set(exp_files) - set(act_files))
            changed = sorted(k for k in (set(exp_files) & set(act_files)) if exp_files[k] != act_files[k])
            findings.append(
                Finding(
                    "R01",
                    "FAIL",
                    f"{rel_dir}/",
                    0,
                    f"Protected directory '{rel_dir}/' drifted from baseline (added={len(added)}, removed={len(removed)}, changed={len(changed)})",
                )
            )

    for rel_dir, exp_inv in expected.get("inventory_dirs", {}).items():
        act_inv = actual["inventory_dirs"].get(rel_dir, {})
        if exp_inv != act_inv:
            findings.append(
                Finding(
                    "R01",
                    "FAIL",
                    f"{rel_dir}/",
                    0,
                    f"Protected artifact directory '{rel_dir}/' drifted from baseline (files={act_inv.get('file_count')} vs {exp_inv.get('file_count')})",
                )
            )


def run_git_status(root: Path) -> tuple[bool, list[tuple[str, str]], str]:
    git_dir = root / ".git"
    if not git_dir.exists():
        return False, [], ".git missing (use --skip-git only in isolated sandboxes)"
    cmd = [
        "git",
        "-c",
        f"safe.directory={root.resolve().as_posix()}",
        "-c",
        "core.quotepath=false",
        "status",
        "--porcelain=v1",
        "-uall",
    ]
    proc = subprocess.run(cmd, cwd=root, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if proc.returncode != 0:
        err = (proc.stderr or proc.stdout).strip()
        return False, [], f"git status failed (exit {proc.returncode}): {err}"
    entries: list[tuple[str, str]] = []
    for raw in proc.stdout.splitlines():
        if len(raw) < 4:
            continue
        status = raw[:2]
        path_part = raw[3:].strip()
        if " -> " in path_part:
            for side in path_part.split(" -> "):
                entries.append((status, side.strip().strip('"').replace("\\", "/")))
        else:
            entries.append((status, path_part.strip('"').replace("\\", "/")))
    return True, entries, ""


def check_r00_and_r01(root: Path, skip_git: bool, findings: list[Finding]) -> None:
    for rel in REQUIRED_PATHS:
        if not (root / rel).exists():
            findings.append(Finding("R00", "FAIL", rel, 0, f"Required v2 path missing: {rel}"))

    verify_readonly_baseline(root, skip_git, findings)

    if skip_git:
        return
    ok, entries, err = run_git_status(root)
    if not ok:
        findings.append(Finding("R00", "FAIL", ".git", 0, err))
        return
    for status, rel_path in entries:
        low = rel_path.lower()
        if any(low.startswith(prefix.lower()) for prefix in STRICT_READONLY_PREFIXES):
            findings.append(Finding("R01", "FAIL", rel_path, 0, f"Read-only directory modified ({status}): {rel_path}"))
        elif status != "??" and any(low.startswith(prefix.lower()) for prefix in TRACKED_READONLY_PREFIXES):
            findings.append(Finding("R01", "FAIL", rel_path, 0, f"Protected artifact directory modified in git ({status}): {rel_path}"))


def check_r02_build_props(root: Path, findings: list[Finding]) -> None:
    props = root / "v2/Directory.Build.props"
    if not props.is_file():
        return
    try:
        tree = ET.fromstring(read_text(props))
    except ET.ParseError as exc:
        findings.append(Finding("R02", "FAIL", "v2/Directory.Build.props", 1, f"Invalid XML in Directory.Build.props: {exc}"))
        return

    found_valid = False
    for elem in tree.iter():
        if xml_local_tag(elem.tag).lower() != "propertygroup":
            continue
        cond = elem.attrib.get("Condition", "")
        if "Guixu.App" not in cond:
            continue
        for child in elem:
            if xml_local_tag(child.tag).lower() != "baseintermediateoutputpath":
                continue
            val = (child.text or "").strip()
            is_ascii = bool(val) and all(ord(c) < 128 for c in val)
            is_external = "$(LOCALAPPDATA)" in val or "$(TEMP)" in val or bool(re.match(r"^[A-Za-z]:[\\/]", val))
            if is_ascii and is_external:
                found_valid = True
                break
        if found_valid:
            break

    if not found_valid:
        findings.append(
            Finding(
                "R02",
                "FAIL",
                "v2/Directory.Build.props",
                1,
                "Missing active ASCII external <BaseIntermediateOutputPath> for Guixu.App (required for WinUI mt.exe on Chinese repo path)",
            )
        )


def xml_has_true_property(path: Path, prop_name: str) -> tuple[bool, str | None]:
    try:
        tree = ET.fromstring(read_text(path))
    except ET.ParseError as exc:
        return False, f"Invalid XML: {exc}"
    target = prop_name.lower()
    for elem in tree.iter():
        if xml_local_tag(elem.tag).lower() == target and (elem.text or "").strip().lower() == "true":
            return True, None
    return False, None


def is_aot_type_info_arg(arg: str, typeinfo_vars: set[str]) -> bool:
    s = arg.strip()
    if ":" in s and not s.startswith('"'):
        parts = s.split(":", 1)
        if re.match(r"^[A-Za-z_]\w*$", parts[0].strip()):
            s = parts[1].strip()
    if AOT_CONTEXT_RE.match(s):
        return True
    if s in typeinfo_vars:
        return True
    return False


def get_cs_texts(path: Path, cache: dict[Path, tuple[str, str]]) -> tuple[str, str]:
    cached = cache.get(path)
    if cached is not None:
        return cached
    raw = read_text(path)
    clean = strip_cs_comments(raw)
    pair = (raw, clean)
    cache[path] = pair
    return pair


def check_r03_aot_json(root: Path, findings: list[Finding], cs_cache: dict[Path, tuple[str, str]]) -> None:
    for rel in AOT_COMPAT_CSPROJS:
        p = root / rel
        if p.is_file():
            ok, err = xml_has_true_property(p, "IsAotCompatible")
            if not ok:
                findings.append(Finding("R03", "FAIL", rel, 1, err or "Missing active <IsAotCompatible>true</IsAotCompatible>"))
    for rel in PUBLISH_AOT_CSPROJS:
        p = root / rel
        if p.is_file():
            ok, err = xml_has_true_property(p, "PublishAot")
            if not ok:
                findings.append(Finding("R03", "FAIL", rel, 1, err or "Missing active <PublishAot>true</PublishAot>"))

    serializer_call_re = re.compile(
        r"\bJsonSerializer\.(?:Serialize|Deserialize|SerializeToElement|SerializeToNode|SerializeToUtf8Bytes|SerializeToDocument|SerializeAsync|DeserializeAsync|DeserializeAsyncEnumerable)(?:\s*<[^;()]*?>)?\s*\("
    )
    member_deser_re = re.compile(r"(?<!JsonSerializer)\.Deserialize(?:\s*<[^;()]*?>)?\s*\(")

    for cs in iter_cs_files(root, AOT_SRC_DIRS):
        _, clean = get_cs_texts(cs, cs_cache)
        rp = rel_posix(cs, root)
        typeinfo_vars = set(JSON_TYPE_INFO_DECL_RE.findall(clean))

        for m in serializer_call_re.finditer(clean):
            body = extract_paren_body(clean, m.end() - 1)
            args = split_top_level_args(body)
            has_bad = (
                len(args) < 2
                or any("typeof(" in a or "JsonSerializerOptions" in a for a in args)
                or not any(is_aot_type_info_arg(a, typeinfo_vars) for a in args[1:])
            )
            if has_bad:
                findings.append(
                    Finding(
                        "R03",
                        "FAIL",
                        rp,
                        line_of(clean, m.start()),
                        "Reflection JsonSerializer call forbidden in AOT project; pass source-generated JsonTypeInfo (GuixuJson/IpcJson/PreviewHostJson)",
                    )
                )

        for m in member_deser_re.finditer(clean):
            body = extract_paren_body(clean, m.end() - 1)
            args = split_top_level_args(body)
            has_bad = (
                len(args) < 1
                or any("typeof(" in a or "JsonSerializerOptions" in a for a in args)
                or not any(is_aot_type_info_arg(a, typeinfo_vars) for a in args)
            )
            if has_bad:
                findings.append(
                    Finding(
                        "R03",
                        "FAIL",
                        rp,
                        line_of(clean, m.start()),
                        "Reflection .Deserialize() call forbidden in AOT project; pass source-generated JsonTypeInfo",
                    )
                )


def flags_include_replace_existing(flags_expr: str) -> bool:
    if re.search(r"\bMOVEFILE_REPLACE_EXISTING\b", flags_expr):
        return True
    for tok in re.findall(r"\b(?:0[xX][0-9A-Fa-f_]+|\d[0-9_]*)[uUlL]*\b", flags_expr):
        num = tok.rstrip("uUlL").replace("_", "")
        try:
            val = int(num, 16) if num.lower().startswith("0x") else int(num, 10)
        except ValueError:
            continue
        if (val & 1) != 0:
            return True
    return False


def check_r04_file_safety(root: Path, findings: list[Finding], cs_cache: dict[Path, tuple[str, str]]) -> None:
    overwrite_re = re.compile(r"\bFile\.(?:Move|Copy)\s*\(")
    move_ex_re = re.compile(r"\bMoveFileEx\s*\(")
    dir_del_re = re.compile(r"\bDirectory\.Delete\s*\(")

    for rel in USER_FILE_OP_FILES:
        p = root / rel
        if not p.is_file():
            continue
        _, clean = get_cs_texts(p, cs_cache)
        for m in overwrite_re.finditer(clean):
            args = split_top_level_args(extract_paren_body(clean, m.end() - 1))
            if len(args) >= 3 and re.match(r"^(?:overwrite\s*:\s*)?true$", args[-1]):
                findings.append(Finding("R04", "FAIL", rel, line_of(clean, m.start()), "Silent overwrite File.Move/Copy(..., true) forbidden in user file operations"))
        for m in move_ex_re.finditer(clean):
            args = split_top_level_args(extract_paren_body(clean, m.end() - 1))
            if len(args) >= 3 and flags_include_replace_existing(args[-1]):
                findings.append(Finding("R04", "FAIL", rel, line_of(clean, m.start()), "MoveFileEx with MOVEFILE_REPLACE_EXISTING (bit 0) forbidden"))
        for m in dir_del_re.finditer(clean):
            args = split_top_level_args(extract_paren_body(clean, m.end() - 1))
            if len(args) >= 2 and re.match(r"^(?:recursive\s*:\s*)?true$", args[-1]):
                findings.append(Finding("R04", "FAIL", rel, line_of(clean, m.start()), "Raw recursive Directory.Delete(..., true) forbidden; use FileOps.DeleteTree"))

    legacy = root / "v2/src/Guixu.Core/LegacyImport.cs"
    if legacy.is_file():
        _, clean = get_cs_texts(legacy, cs_cache)
        src_ref = re.compile(r"\b(?:source|from)\b")
        single_write_re = re.compile(
            r"\b(?:File\.(?:Delete|WriteAllText|WriteAllBytes|WriteAllLines|AppendAllText|AppendAllLines|Create|OpenWrite)|Directory\.Delete)\s*\("
        )
        move_re = re.compile(r"\b(?:File\.Move|Directory\.Move)\s*\(")
        for m in single_write_re.finditer(clean):
            args = split_top_level_args(extract_paren_body(clean, m.end() - 1))
            if args and src_ref.search(args[0]):
                findings.append(
                    Finding("R04", "FAIL", "v2/src/Guixu.Core/LegacyImport.cs", line_of(clean, m.start()), "LegacyImport must treat 1.4.0 source folder as strictly read-only")
                )
        for m in move_re.finditer(clean):
            args = split_top_level_args(extract_paren_body(clean, m.end() - 1))
            if any(src_ref.search(a) for a in args[:2]):
                findings.append(
                    Finding("R04", "FAIL", "v2/src/Guixu.Core/LegacyImport.cs", line_of(clean, m.start()), "LegacyImport must not move 1.4.0 source files")
                )


def check_r05_regex_timeout(root: Path, findings: list[Finding], cs_cache: dict[Path, tuple[str, str]]) -> None:
    regex_call_re = re.compile(
        r"\b(?:new\s+(?:global::)?(?:System\.Text\.RegularExpressions\.)?Regex|(?:global::)?(?:System\.Text\.RegularExpressions\.)?Regex\.(?:IsMatch|Match|Matches|Replace|Split|Count|EnumerateMatches))\s*\("
    )
    for cs in iter_cs_files(root, ("v2/src",)):
        _, clean = get_cs_texts(cs, cs_cache)
        rp = rel_posix(cs, root)
        for m in regex_call_re.finditer(clean):
            body = extract_paren_body(clean, m.end() - 1)
            if "InfiniteMatchTimeout" in body or "InfiniteTimeSpan" in body:
                findings.append(Finding("R05", "FAIL", rp, line_of(clean, m.start()), "Infinite Regex timeout forbidden (ReDoS risk)"))
            elif "TimeSpan" not in body:
                findings.append(Finding("R05", "FAIL", rp, line_of(clean, m.start()), "Runtime Regex call missing explicit TimeSpan timeout (ReDoS guard)"))


def check_r06_sql_injection(root: Path, findings: list[Finding], cs_cache: dict[Path, tuple[str, str]]) -> None:
    cs_interp_re = re.compile(r'\bCommandText\s*\+?\=\s*(?:\$+(?:@|"+)|@\$")')
    cs_concat_re = re.compile(r'\bCommandText\s*\+?\=\s*"[^"]*\b(?:SELECT|INSERT|UPDATE|DELETE|DROP|ALTER)\b[^"]*"\s*\+', re.IGNORECASE)
    db_call_re = re.compile(r"\.(?:Run|Scalar|Rows|First|Each|Prepare)\s*\(")
    unsafe_interp_sql_re = re.compile(
        r"(?:(?:=|!=|<>|<=?|>=?|\bLIKE\b)\s*(?:'[^']*\{|\"?\{)|\bVALUES\s*\([^)]*\{|\bIN\s*\([^)]*\{)",
        re.IGNORECASE | re.DOTALL,
    )

    for cs in iter_cs_files(root, ("v2/src",)):
        _, clean = get_cs_texts(cs, cs_cache)
        rp = rel_posix(cs, root)
        for rx in (cs_interp_re, cs_concat_re):
            for m in rx.finditer(clean):
                findings.append(Finding("R06", "FAIL", rp, line_of(clean, m.start()), "Interpolated/concatenated SQL in CommandText forbidden; use parameterized queries"))
        for m in db_call_re.finditer(clean):
            args = split_top_level_args(extract_paren_body(clean, m.end() - 1))
            if not args:
                continue
            sql_arg = args[0].lstrip()
            if re.match(r'^(?:\$+(?:@|"+)|@\$")', sql_arg) and unsafe_interp_sql_re.search(sql_arg):
                findings.append(Finding("R06", "FAIL", rp, line_of(clean, m.start()), "Interpolated SQL value forbidden in Db helper; use '?' parameters"))


def check_r07_secrets(root: Path, findings: list[Finding], cs_cache: dict[Path, tuple[str, str]]) -> None:
    secret_res = (
        re.compile(r"sk-[A-Za-z0-9_-]{20,}"),
        re.compile(r"Bearer\s+[A-Za-z0-9._-]{20,}"),
        re.compile(r"(?i)\b(?:api_key|apikey|secret_key)\s*=\s*[\"'][^\"'\s]{12,}[\"']"),
    )
    for cs in iter_cs_files(root, ("v2/src",)):
        raw, _ = get_cs_texts(cs, cs_cache)
        rp = rel_posix(cs, root)
        for rx in secret_res:
            for m in rx.finditer(raw):
                findings.append(Finding("R07", "FAIL", rp, line_of(raw, m.start()), "Hardcoded API key or Bearer secret detected"))

    py_targets: list[Path] = []
    if (root / "v2/packaging").is_dir():
        py_targets.extend(sorted((root / "v2/packaging").glob("*.py")))
    for path in py_targets:
        text = read_text(path)
        rp = rel_posix(path, root)
        for rx in secret_res:
            for m in rx.finditer(text):
                findings.append(Finding("R07", "FAIL", rp, line_of(text, m.start()), "Hardcoded API key or Bearer secret detected"))

    ai_router = root / "v2/src/Guixu.Core/AiRouter.cs"
    if ai_router.is_file():
        _, clean = get_cs_texts(ai_router, cs_cache)
        for m in re.finditer(r'\[JsonPropertyName\s*\(\s*"api_key"\s*\)\]', clean):
            findings.append(
                Finding("R07", "FAIL", "v2/src/Guixu.Core/AiRouter.cs", line_of(clean, m.start()), 'Plaintext JsonPropertyName("api_key") forbidden; store DPAPI api_key_protected only')
            )

    weekly = root / "v2/src/Guixu.Core/WeeklyReport.cs"
    if weekly.is_file():
        _, clean = get_cs_texts(weekly, cs_cache)
        m = re.search(r"\bExportToFile\s*\(", clean)
        if m:
            tail = clean[m.start() : m.start() + 1800]
            if ".WithoutSecrets()" not in tail:
                findings.append(
                    Finding("R07", "FAIL", "v2/src/Guixu.Core/WeeklyReport.cs", line_of(clean, m.start()), "ConfigPortability.ExportToFile must strip AI secrets via .WithoutSecrets()")
                )


def check_r08_debug_residue(root: Path, release_ready: bool, findings: list[Finding], cs_cache: dict[Path, tuple[str, str]]) -> None:
    sev = "FAIL" if release_ready else "WARN"
    dbg_code_res = (
        (re.compile(r"\bDebugger\.(?:Launch|Break)\s*\("), "Debugger.Launch/Break residue"),
        (re.compile(r"\b(?:Debug|Trace)\.Write(?:Line)?\s*\("), "Debug/Trace.WriteLine residue"),
        (re.compile(r"^\s*#define\s+DEBUG_", re.MULTILINE), "Temporary #define DEBUG_* macro"),
    )
    dbg_raw_re = re.compile(r"\b(?:TODO|FIXME)\s*\(\s*debug\s*\)", re.IGNORECASE)
    console_re = re.compile(r"\bConsole\.Write(?:Line)?\s*\(")

    for cs in iter_cs_files(root, ("v2/src",)):
        raw, clean = get_cs_texts(cs, cs_cache)
        rp = rel_posix(cs, root)
        for rx, msg in dbg_code_res:
            for m in rx.finditer(clean):
                findings.append(Finding("R08", sev, rp, line_of(clean, m.start()), msg))
        for m in dbg_raw_re.finditer(raw):
            findings.append(Finding("R08", sev, rp, line_of(raw, m.start()), "Temporary debug marker TODO(debug)/FIXME(debug)"))
        if any(rp.startswith(prefix + "/") for prefix in NO_CONSOLE_DIRS):
            for m in console_re.finditer(clean):
                findings.append(Finding("R08", sev, rp, line_of(clean, m.start()), "Console.WriteLine residue in library/GUI project"))

    py_dbg_re = re.compile(r"\b(?:breakpoint\s*\(|pdb\.set_trace\s*\()")
    if (root / "v2/packaging").is_dir():
        for py in sorted((root / "v2/packaging").glob("*.py")):
            text = read_text(py)
            rp = rel_posix(py, root)
            for m in py_dbg_re.finditer(text):
                findings.append(Finding("R08", sev, rp, line_of(text, m.start()), "Python debugger breakpoint residue"))


def check_r09_prerelease_version(root: Path, release_ready: bool, findings: list[Finding]) -> None:
    sev = "FAIL" if release_ready else "WARN"
    prerelease_re = re.compile(r"-[0-9A-Za-z][0-9A-Za-z.-]*")
    for rel in RELEASE_VERSION_CSPROJS:
        p = root / rel
        if not p.is_file():
            continue
        try:
            tree = ET.fromstring(read_text(p))
        except ET.ParseError as exc:
            findings.append(Finding("R09", "FAIL", rel, 1, f"Invalid XML in {rel}: {exc}"))
            continue
        for elem in tree.iter():
            if xml_local_tag(elem.tag).lower() == "version":
                ver = (elem.text or "").strip()
                if prerelease_re.search(ver):
                    findings.append(Finding("R09", sev, rel, 1, f"Pre-release version tag '{ver}' not allowed for release-ready build"))


def run_all(root: Path, skip_git: bool, release_ready: bool) -> list[Finding]:
    findings: list[Finding] = []
    cs_cache: dict[Path, tuple[str, str]] = {}
    check_r00_and_r01(root, skip_git, findings)
    check_r02_build_props(root, findings)
    check_r03_aot_json(root, findings, cs_cache)
    check_r04_file_safety(root, findings, cs_cache)
    check_r05_regex_timeout(root, findings, cs_cache)
    check_r06_sql_injection(root, findings, cs_cache)
    check_r07_secrets(root, findings, cs_cache)
    check_r08_debug_residue(root, release_ready, findings, cs_cache)
    check_r09_prerelease_version(root, release_ready, findings)
    return findings


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Guixu deterministic redline checker (R00..R09).")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1], help="Repository root path")
    parser.add_argument("--skip-git", action="store_true", help="Skip .git checks (sandbox mode only)")
    parser.add_argument("--release-ready", action="store_true", help="Upgrade debug/pre-release WARN rules to FAIL")
    parser.add_argument("--json", action="store_true", help="Emit JSON output")
    parser.add_argument("--refresh-readonly-baseline", action="store_true", help="Regenerate tools/readonly_baseline.json from current workspace")
    args = parser.parse_args(argv)

    root = args.root.resolve()
    if args.refresh_readonly_baseline:
        data = compute_readonly_baseline(root)
        out_path = root / BASELINE_FILE
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"Updated {BASELINE_FILE}")
        return 0

    findings = run_all(root, args.skip_git, args.release_ready)
    fails = [f for f in findings if f.severity == "FAIL"]
    warns = [f for f in findings if f.severity == "WARN"]

    if args.json:
        print(json.dumps({"fails": len(fails), "warns": len(warns), "findings": [asdict(f) for f in findings]}, ensure_ascii=False, indent=2))
    else:
        for f in findings:
            loc = f"{f.path}:{f.line}" if f.line else f.path
            print(f"[{f.severity}] {f.rule} {loc} - {f.message}")
        mode = "release-ready" if args.release_ready else "default"
        print(f"Redlines ({mode}): {len(fails)} FAIL, {len(warns)} WARN")

    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
