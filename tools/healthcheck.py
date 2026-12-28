#!/usr/bin/env python3
"""Guixu workspace healthcheck (routine hygiene & anti-drift audit).

Usage:
    python -X utf8 tools/healthcheck.py [--verbose] [--skip-git]
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REQUIRED_SKILLS = (
    "Asher-mode",
    "Asher-blast-radius",
    "Asher-reviewer",
    "Asher-correct",
    "Asher-healthcheck",
    "Asher-unslop",
)
REQUIRED_RULES = {f"R{i:02d}" for i in range(10)}
AGENTS_MAX_LINES = 120
SKILL_WARN_LINES = 140
SKILL_MAX_LINES = 200
MAX_UNCOMMITTED_WARN = 25


def run_cmd(cmd: list[str]) -> tuple[int, str, str]:
    proc = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace")
    return proc.returncode, proc.stdout, proc.stderr


def parse_frontmatter(text: str) -> dict[str, str] | None:
    lines = text.splitlines()
    if len(lines) < 3 or lines[0].strip() != "---":
        return None
    end = None
    for idx in range(1, len(lines)):
        if lines[idx].strip() == "---":
            end = idx
            break
    if end is None:
        return None
    meta: dict[str, str] = {}
    for line in lines[1:end]:
        if ":" in line:
            k, v = line.split(":", 1)
            meta[k.strip()] = v.strip().strip('"').strip("'")
    return meta


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Guixu workflow healthcheck")
    parser.add_argument("--verbose", action="store_true", help="Print all check details even when healthy")
    parser.add_argument("--skip-git", action="store_true", help="Skip git workspace checks")
    args = parser.parse_args(argv)

    fails: list[str] = []
    warns: list[str] = []
    oks: list[str] = []

    # 1. Red-First self-test validity (must cover all R00..R09)
    rf_script = ROOT / "tools" / "test_redlines_redfirst.py"
    if not rf_script.is_file():
        fails.append("Missing tools/test_redlines_redfirst.py")
    else:
        rf_cmd = [sys.executable, "-X", "utf8", str(rf_script)]
        if args.skip_git:
            rf_cmd.append("--skip-git")
        code, stdout, stderr = run_cmd(rf_cmd)
        covered_rules = set(re.findall(r"\[RED-OK\]\s+(R\d{2})\b", stdout))
        red_ok_count = len(re.findall(r"\[RED-OK\]", stdout))
        missing_rules = sorted(REQUIRED_RULES - covered_rules)
        if code != 0 or missing_rules:
            tail = (stdout.strip() or stderr.strip()).splitlines()[-1] if (stdout.strip() or stderr.strip()) else ""
            fails.append(f"Red-First failed (exit={code}, RED-OK={red_ok_count}, missing={missing_rules}): {tail}")
        else:
            oks.append(f"Red-First valid ({red_ok_count} fault injections covering R00..R09)")

    # 2. AGENTS.md length and mandatory bindings
    agents_md = ROOT / "AGENTS.md"
    agents_ok = True
    if not agents_md.is_file():
        fails.append("Missing AGENTS.md")
        agents_ok = False
    else:
        agents_text = agents_md.read_text(encoding="utf-8-sig")
        line_count = len(agents_text.splitlines())
        if line_count > AGENTS_MAX_LINES:
            fails.append(f"AGENTS.md exceeds {AGENTS_MAX_LINES} lines ({line_count})")
            agents_ok = False
        for ref in ("RELEASE_CHECKLIST.md", "tools/verify_all.ps1", "Asher-mode"):
            if ref not in agents_text:
                fails.append(f"AGENTS.md missing mandatory reference: {ref}")
                agents_ok = False
        if agents_ok:
            oks.append(f"AGENTS.md concise ({line_count}/{AGENTS_MAX_LINES} lines)")

    # 3. RELEASE_CHECKLIST.md three-layer binding
    checklist = ROOT / "RELEASE_CHECKLIST.md"
    checklist_ok = True
    if not checklist.is_file() or not checklist.read_text(encoding="utf-8-sig").strip():
        fails.append("Missing or empty RELEASE_CHECKLIST.md")
        checklist_ok = False
    else:
        for layer_rel in (
            "AGENTS.md",
            ".agents/skills/Asher-mode/SKILL.md",
            ".agents/skills/Asher-reviewer/SKILL.md",
        ):
            lp = ROOT / layer_rel
            if not lp.is_file() or "RELEASE_CHECKLIST.md" not in lp.read_text(encoding="utf-8-sig"):
                fails.append(f"RELEASE_CHECKLIST.md binding missing in {layer_rel}")
                checklist_ok = False
    if checklist_ok:
        oks.append("RELEASE_CHECKLIST.md 3-layer binding verified")

    # 4. All skills frontmatter & length (.agents/skills/*/SKILL.md)
    skills_dir = ROOT / ".agents" / "skills"
    skills_ok = True
    for req_name in REQUIRED_SKILLS:
        if not (skills_dir / req_name / "SKILL.md").is_file():
            fails.append(f"Missing required skill: .agents/skills/{req_name}/SKILL.md")
            skills_ok = False

    discovered = sorted(skills_dir.glob("*/SKILL.md")) if skills_dir.is_dir() else []
    for sp in discovered:
        name = sp.parent.name
        text = sp.read_text(encoding="utf-8-sig")
        fm = parse_frontmatter(text)
        if not fm or not fm.get("name") or not fm.get("description"):
            fails.append(f"Skill {name} has invalid/missing YAML frontmatter (name/description)")
            skills_ok = False
        elif fm.get("name") != name:
            fails.append(f"Skill {name} frontmatter name mismatch: '{fm.get('name')}'")
            skills_ok = False
        lines = len(text.splitlines())
        if lines > SKILL_MAX_LINES:
            fails.append(f"Skill {name} too long ({lines} > {SKILL_MAX_LINES} lines)")
            skills_ok = False
        elif lines > SKILL_WARN_LINES:
            warns.append(f"Skill {name} approaching length cap ({lines} lines)")
    if skills_ok:
        oks.append(f"All {len(discovered)} workspace skills frontmatter and size OK")

    # 5. verify_all.ps1 pure ASCII / no BOM / anti-fake-green & selftest exit propagation
    verify_ps1 = ROOT / "tools" / "verify_all.ps1"
    verify_ok = True
    if not verify_ps1.is_file():
        fails.append("Missing tools/verify_all.ps1")
        verify_ok = False
    else:
        raw = verify_ps1.read_bytes()
        if raw.startswith(b"\xef\xbb\xbf"):
            fails.append("tools/verify_all.ps1 contains UTF-8 BOM (forbidden for PowerShell 5.1)")
            verify_ok = False
        elif any(b >= 128 for b in raw):
            fails.append("tools/verify_all.ps1 contains non-ASCII bytes (must be pure ASCII)")
            verify_ok = False
        else:
            vtext = raw.decode("ascii")
            for token in (
                '$ErrorActionPreference = "Continue"',
                "UTF8Encoding",
                "$LASTEXITCODE",
                "results.trx",
                "Ran (\\d+) tests?",
            ):
                if token not in vtext:
                    fails.append(f"tools/verify_all.ps1 missing guard: {token}")
                    verify_ok = False
    if verify_ok:
        oks.append("tools/verify_all.ps1 pure ASCII, no BOM, UTF-8 & anti-fake-green guards OK")

    selftest_py = ROOT / "v2" / "tests" / "ui" / "selftest.py"
    if not selftest_py.is_file():
        fails.append("Missing v2/tests/ui/selftest.py")
    else:
        st_text = selftest_py.read_text(encoding="utf-8-sig")
        if "sys.exit(" not in st_text:
            fails.append("v2/tests/ui/selftest.py missing explicit sys.exit propagation")
        else:
            oks.append("v2/tests/ui/selftest.py exit-code propagation OK")

    # 6. Read-only cleanliness (R01) & git uncommitted diff scale
    checker_script = ROOT / "tools" / "check_redlines.py"
    chk_cmd = [sys.executable, "-X", "utf8", str(checker_script), "--json"]
    if args.skip_git:
        chk_cmd.append("--skip-git")
    c_code, c_out, c_err = run_cmd(chk_cmd)
    try:
        c_data = json.loads(c_out)
        r01_hits = [f for f in c_data.get("findings", []) if f.get("rule") == "R01" and f.get("severity") == "FAIL"]
        if r01_hits:
            fails.append(f"Read-only directory violation(s): {r01_hits}")
        else:
            oks.append("Read-only directories clean (R01 0 FAIL)")
    except json.JSONDecodeError:
        fails.append(f"check_redlines.py --json invalid output (exit={c_code}): {(c_err or c_out).strip()}")

    if not args.skip_git:
        code, stdout, stderr = run_cmd([
            "git",
            "-c",
            f"safe.directory={ROOT.resolve().as_posix()}",
            "-c",
            "core.quotepath=false",
            "status",
            "--porcelain=v1",
            "-uall",
        ])
        if code != 0:
            fails.append(f"git status failed: {(stderr or stdout).strip()}")
        else:
            lines = [ln for ln in stdout.splitlines() if len(ln) >= 4]
            non_draft = [ln for ln in lines if not (ln[:2] == "??" and ln[3:].strip().strip('"').startswith("软著材料/"))]
            if len(non_draft) > MAX_UNCOMMITTED_WARN:
                warns.append(f"Large uncommitted workspace diff: {len(non_draft)} files")
            oks.append(f"Git workspace checked ({len(non_draft)} active uncommitted files)")

    if not fails and not warns and not args.verbose:
        print(f"HEALTHCHECK OK ({len(oks)} checks passed, 0 WARN, 0 FAIL)")
        return 0

    for item in oks:
        if args.verbose or fails or warns:
            print(f"[OK] {item}")
    for item in warns:
        print(f"[WARN] {item}")
    for item in fails:
        print(f"[FAIL] {item}")
    status = "FAIL" if fails else ("WARN" if warns else "OK")
    print(f"HEALTHCHECK {status} ({len(oks)} OK, {len(warns)} WARN, {len(fails)} FAIL)")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
