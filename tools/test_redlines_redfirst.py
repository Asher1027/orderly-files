#!/usr/bin/env python3
"""Red-First fault-injection self-test for tools/check_redlines.py.

Copies real repository files into an isolated sandbox once, injects concrete
faults for every rule R00..R09 (covering XML comments, C# verbatim/raw strings,
AOT overloads, bitmask flags, SQL raw interpolation, and untracked/gitignored
protected directories), and asserts check_redlines.py catches every fault.
"""
from __future__ import annotations

import argparse
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from contextlib import contextmanager, redirect_stdout
from pathlib import Path
from typing import Iterator

ROOT = Path(__file__).resolve().parents[1]
TOOLS_DIR = Path(__file__).resolve().parent
CHECKER = TOOLS_DIR / "check_redlines.py"
IGNORE_DIRS = {"bin", "obj", "artifacts", "TestResults", ".vs", "__pycache__"}

if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))
import check_redlines  # noqa: E402


def run_checker_cli(target_root: Path, *extra_args: str) -> tuple[int, dict]:
    cmd = [sys.executable, "-X", "utf8", str(CHECKER), "--root", str(target_root), "--json", *extra_args]
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if not proc.stdout.strip():
        raise AssertionError(f"Checker CLI produced empty stdout (exit {proc.returncode}): {proc.stderr}")
    return proc.returncode, json.loads(proc.stdout)


def run_checker(target_root: Path, *extra_args: str) -> tuple[int, dict]:
    buf = io.StringIO()
    with redirect_stdout(buf):
        code = check_redlines.main(["--root", str(target_root), "--json", *extra_args])
    out = buf.getvalue()
    if not out.strip():
        raise AssertionError(f"Checker produced empty stdout (exit {code})")
    return code, json.loads(out)


def make_sandbox(dest: Path) -> Path:
    (dest / "v2").mkdir(parents=True)
    for rel in ("v2/Guixu.slnx", "v2/Directory.Build.props"):
        shutil.copy2(ROOT / rel, dest / rel)

    def ignore(_dir: str, names: list[str]) -> set[str]:
        return {n for n in names if n in IGNORE_DIRS}

    shutil.copytree(ROOT / "v2" / "src", dest / "v2" / "src", ignore=ignore)
    shutil.copytree(ROOT / "v2" / "tests" / "Guixu.Core.Tests", dest / "v2" / "tests" / "Guixu.Core.Tests", ignore=ignore)
    return dest


@contextmanager
def mutate_file(path: Path, transform) -> Iterator[None]:
    existed = path.exists()
    original = path.read_bytes() if existed else None
    try:
        transform(path)
        yield
    finally:
        if existed and original is not None:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(original)
        elif not existed and path.exists():
            path.unlink()


def init_git_repo(repo: Path) -> None:
    env = dict(os.environ, GIT_AUTHOR_NAME="RedFirst", GIT_AUTHOR_EMAIL="red@local", GIT_COMMITTER_NAME="RedFirst", GIT_COMMITTER_EMAIL="red@local")
    for args in (
        ["git", "init", "-q"],
        ["git", "config", "core.autocrlf", "false"],
        ["git", "add", ".gitignore", "v2", "third_party", "tools"],
        ["git", "commit", "-q", "-m", "baseline"],
    ):
        subprocess.run(args, cwd=repo, env=env, check=True, capture_output=True)


def append_text(snippet: str):
    def _fn(p: Path) -> None:
        p.write_text(p.read_text(encoding="utf-8") + snippet, encoding="utf-8")
    return _fn


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Red-First fault-injection self-test")
    parser.add_argument("--skip-git", action="store_true", help="Skip git check on real repo baseline")
    args = parser.parse_args(argv)

    base_args = ("--skip-git",) if args.skip_git else ()
    base_code, base_data = run_checker_cli(ROOT, *base_args)
    if base_code != 0 or base_data["fails"] != 0:
        print(f"[FAIL] Real repo baseline has {base_data['fails']} FAIL(s): {base_data['findings']}")
        return 1
    print(f"[BASE-OK] Real repo baseline 0 FAIL ({base_data['warns']} WARN)")

    count = 0

    def assert_rule_fails(code: int, data: dict, rule: str, label: str, expected_path: str | None = None) -> None:
        nonlocal count
        hits = [
            f
            for f in data["findings"]
            if f["rule"] == rule and f["severity"] == "FAIL" and (expected_path is None or f["path"] == expected_path)
        ]
        if code == 0 or not hits:
            raise AssertionError(f"[{label}] Expected {rule} FAIL (path={expected_path}), got exit={code}, findings={data['findings']}")
        count += 1
        print(f"[RED-OK] {rule} {label}")

    with tempfile.TemporaryDirectory(prefix="guixu-redfirst-") as tmp:
        sb = make_sandbox(Path(tmp) / "sb")

        # R00: missing .git without --skip-git, and missing v2/Guixu.slnx
        code, data = run_checker(sb)
        assert_rule_fails(code, data, "R00", "missing .git without --skip-git", ".git")

        with mutate_file(sb / "v2" / "Guixu.slnx", lambda p: p.unlink()):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R00", "missing v2/Guixu.slnx", "v2/Guixu.slnx")

        # R02: missing or XML-commented Guixu.App BaseIntermediateOutputPath
        with mutate_file(
            sb / "v2" / "Directory.Build.props",
            lambda p: p.write_text(
                "<Project><!-- <PropertyGroup Condition=\"'$(MSBuildProjectName)' == 'Guixu.App'\"><BaseIntermediateOutputPath>$(LOCALAPPDATA)\\x\\</BaseIntermediateOutputPath></PropertyGroup> --></Project>\n",
                encoding="utf-8",
            ),
        ):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R02", "commented-out Guixu.App BaseIntermediateOutputPath", "v2/Directory.Build.props")

        # R03: AOT reflection JSON forms & XML-commented AOT flags
        models_rel = "v2/src/Guixu.Core/Models.cs"
        models_p = sb / models_rel
        for label, snippet in (
            ("generic JsonSerializer.Deserialize<T>", '\nclass _Rf1 { object? X() => JsonSerializer.Deserialize<string>("null"); }\n'),
            ("single-arg JsonSerializer.Serialize(obj)", "\nclass _Rf2 { string X(object o) => JsonSerializer.Serialize(o); }\n"),
            ("options-variable JsonSerializer.Serialize(o, JsonOpts)", "\nclass _Rf3 { string X(object o, JsonSerializerOptions JsonOpts) => JsonSerializer.Serialize(o, JsonOpts); }\n"),
            ("typeof(T) JsonSerializer.Deserialize(s, typeof(string))", '\nclass _Rf4 { object? X(string s) => JsonSerializer.Deserialize(s, typeof(string)); }\n'),
            ("JsonNode.Deserialize<string>() reflection", "\nclass _Rf5 { string? X(System.Text.Json.Nodes.JsonNode n) => n.Deserialize<string>(); }\n"),
        ):
            with mutate_file(models_p, append_text(snippet)):
                code, data = run_checker(sb, "--skip-git")
                assert_rule_fails(code, data, "R03", label, models_rel)

        with mutate_file(
            sb / "v2/src/Guixu.Agent/Guixu.Agent.csproj",
            lambda p: p.write_text(p.read_text(encoding="utf-8").replace("<PublishAot>true</PublishAot>", "<!-- <PublishAot>true</PublishAot> -->"), encoding="utf-8"),
        ):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R03", "XML-commented PublishAot in Guixu.Agent.csproj", "v2/src/Guixu.Agent/Guixu.Agent.csproj")

        with mutate_file(
            sb / "v2/src/Guixu.Core/Guixu.Core.csproj",
            lambda p: p.write_text(p.read_text(encoding="utf-8").replace("<IsAotCompatible>true</IsAotCompatible>", ""), encoding="utf-8"),
        ):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R03", "removed IsAotCompatible in Guixu.Core.csproj", "v2/src/Guixu.Core/Guixu.Core.csproj")

        # R04: silent overwrite with verbatim path, MoveFileEx bitmask (1u / 0x3), raw Directory.Delete, LegacyImport write
        op_rel = "v2/src/Guixu.Core/OperationEngine.cs"
        for label, snippet in (
            (r'File.Move(@"C:\tmp\", b, overwrite: true)', '\nclass _RfOp1 { void Bad(string b) => File.Move(@"C:\\tmp\\", b, overwrite: true); }\n'),
            ("MoveFileEx(..., 1u)", "\nclass _RfOp2 { void Bad(string a, string b) => Native.MoveFileEx(a, b, 1u); }\n"),
            ("MoveFileEx(..., 0x3)", "\nclass _RfOp3 { void Bad(string a, string b) => Native.MoveFileEx(a, b, 0x3); }\n"),
            ("raw Directory.Delete(p, recursive: true)", "\nclass _RfOp4 { void Bad(string p) => Directory.Delete(p, recursive: true); }\n"),
        ):
            with mutate_file(sb / op_rel, append_text(snippet)):
                code, data = run_checker(sb, "--skip-git")
                assert_rule_fails(code, data, "R04", label, op_rel)

        leg_rel = "v2/src/Guixu.Core/LegacyImport.cs"
        with mutate_file(
            sb / leg_rel,
            append_text('\nclass _RfLeg { void Bad(string source) => File.WriteAllText(Path.Combine(source, "x.txt"), "y"); }\n'),
        ):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R04", "LegacyImport writing into 1.4.0 source", leg_rel)

        # R05: Regex without timeout, block comment glue, full-qualified name, verbatim backslash, Count, Infinite timeout
        rm_rel = "v2/src/Guixu.Core/RuleMatcher.cs"
        for label, snippet in (
            ("new/*c*/Regex(p) block-comment bypass", "\nclass _RfRx1 { object Bad(string p) => new/*c*/Regex(p); }\n"),
            ("full-qualified System.Text.RegularExpressions.Regex", "\nclass _RfRx2 { object Bad(string p) => new System.Text.RegularExpressions.Regex(p); }\n"),
            (r'Regex.IsMatch(s, @"\") before later TimeSpan', '\nclass _RfRx3 { bool Bad(string s) { var ok = Regex.IsMatch(s, @"\\"); var t = TimeSpan.FromSeconds(1); return ok && t.Ticks > 0; } }\n'),
            ("Regex.Count without TimeSpan", "\nclass _RfRx4 { int Bad(string s, string p) => Regex.Count(s, p); }\n"),
            ("Regex.InfiniteMatchTimeout", "\nclass _RfRx5 { object Bad(string p) => new Regex(p, RegexOptions.None, Regex.InfiniteMatchTimeout); }\n"),
            ("Timeout.InfiniteTimeSpan", "\nclass _RfRx6 { object Bad(string p) => new Regex(p, RegexOptions.None, Timeout.InfiniteTimeSpan); }\n"),
        ):
            with mutate_file(sb / rm_rel, append_text(snippet)):
                code, data = run_checker(sb, "--skip-git")
                assert_rule_fails(code, data, "R05", label, rm_rel)

        # R06: Interpolated SQL in CommandText, raw $"""...""" in Db.Run, LIKE '%{q}%', IN ({ids})
        hs_rel = "v2/src/Guixu.Core/HistoryStore.cs"
        with mutate_file(
            sb / hs_rel,
            append_text('\nclass _RfSql1 { void Bad(Microsoft.Data.Sqlite.SqliteCommand c, string id) { c.CommandText = $"SELECT * FROM tasks WHERE id={id}"; } }\n'),
        ):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R06", "interpolated SQL CommandText", hs_rel)

        ss_rel = "v2/src/Guixu.Core/SuggestionStore.cs"
        for label, snippet in (
            ('raw interpolated $"""...""" in Db.Run', '\nclass _RfSql2 { void Bad(Db db, string k) { db.Run($"""DELETE FROM habits WHERE pattern_key={k}"""); } }\n'),
            ("interpolated LIKE '%{q}%'", '\nclass _RfSql3 { void Bad(Db db, string q) { db.Rows($"SELECT * FROM habits WHERE keyword LIKE \'%{q}%\'"); } }\n'),
            ("interpolated IN ({ids})", '\nclass _RfSql4 { void Bad(Db db, string ids) { db.Rows($"SELECT * FROM habits WHERE count IN ({ids})"); } }\n'),
        ):
            with mutate_file(sb / ss_rel, append_text(snippet)):
                code, data = run_checker(sb, "--skip-git")
                assert_rule_fails(code, data, "R06", label, ss_rel)

        # R07: Hardcoded secret, plaintext api_key field, missing WithoutSecrets
        ar_rel = "v2/src/Guixu.Core/AiRouter.cs"
        with mutate_file(sb / ar_rel, append_text('\nclass _RfSec { string K = "sk-abcdefghijklmnopqrstuvwxyz1234"; }\n')):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R07", "hardcoded sk-* API key", ar_rel)

        with mutate_file(sb / ar_rel, append_text('\nclass _RfPlain { [JsonPropertyName("api_key")] public string? K { get; set; } }\n')):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R07", 'plaintext JsonPropertyName("api_key")', ar_rel)

        wr_rel = "v2/src/Guixu.Core/WeeklyReport.cs"
        with mutate_file(sb / wr_rel, lambda p: p.write_text(p.read_text(encoding="utf-8").replace(".WithoutSecrets()", ".Clone()"), encoding="utf-8")):
            code, data = run_checker(sb, "--skip-git")
            assert_rule_fails(code, data, "R07", "ExportToFile missing WithoutSecrets()", wr_rel)

        # R08: Debug residue WARN in default, FAIL under --release-ready (locked to Models.cs)
        with mutate_file(models_p, append_text('\nclass _RfDbg { void D() => System.Diagnostics.Debug.WriteLine("tmp"); }\n')):
            code_def, data_def = run_checker(sb, "--skip-git")
            r08_w = [f for f in data_def["findings"] if f["rule"] == "R08" and f["severity"] == "WARN" and f["path"] == models_rel]
            if code_def != 0 or not r08_w:
                raise AssertionError(f"[R08 default] Expected exit=0 + WARN on {models_rel}, got exit={code_def}, findings={data_def['findings']}")
            code_rel, data_rel = run_checker_cli(sb, "--skip-git", "--release-ready")
            assert_rule_fails(code_rel, data_rel, "R08", "Debug.WriteLine FAIL under --release-ready", models_rel)

        # R09: Normalize versions first; verify XML comment does NOT false-positive; inject -rc1
        ver_files = [
            sb / "v2/src/Guixu.App/Guixu.App.csproj",
            sb / "v2/src/Guixu.Agent/Guixu.Agent.csproj",
            sb / "v2/src/Guixu.PreviewHost/Guixu.PreviewHost.csproj",
        ]
        backups = {p: p.read_bytes() for p in ver_files}
        try:
            for p in ver_files:
                text = re.sub(r"<Version>[^<]+</Version>", "<!-- <Version>2.0.0-alpha.0</Version> -->\n    <Version>2.0.0</Version>", p.read_text(encoding="utf-8"))
                p.write_text(text, encoding="utf-8")
            clean_code, clean_data = run_checker(sb, "--skip-git", "--release-ready")
            if clean_code != 0 or [f for f in clean_data["findings"] if f["rule"] == "R09"]:
                raise AssertionError(f"[R09 normalized+comment] Expected clean pass, got exit={clean_code}, findings={clean_data['findings']}")

            ver_files[0].write_text(ver_files[0].read_text(encoding="utf-8").replace("<Version>2.0.0</Version>", "<Version>2.0.0-rc1</Version>"), encoding="utf-8")
            code_def, data_def = run_checker(sb, "--skip-git")
            r09_w = [f for f in data_def["findings"] if f["rule"] == "R09" and f["severity"] == "WARN" and f["path"] == "v2/src/Guixu.App/Guixu.App.csproj"]
            if code_def != 0 or not r09_w:
                raise AssertionError(f"[R09 default] Expected exit=0 + WARN, got exit={code_def}, findings={data_def['findings']}")
            code_rel, data_rel = run_checker(sb, "--skip-git", "--release-ready")
            assert_rule_fails(code_rel, data_rel, "R09", "pre-release -rc1 version FAIL under --release-ready", "v2/src/Guixu.App/Guixu.App.csproj")
        finally:
            for p, raw in backups.items():
                p.write_bytes(raw)

        # R01: Real-world git repo with gitignored release/, untracked 软著材料/, and tracked third_party/
        (sb / ".gitignore").write_text("release/\n", encoding="utf-8")
        (sb / "third_party/qt-notices").mkdir(parents=True)
        (sb / "third_party/qt-notices/README.md").write_text("ok\n", encoding="utf-8")
        (sb / "软著材料").mkdir(parents=True)
        (sb / "软著材料/doc.md").write_text("draft\n", encoding="utf-8")
        (sb / "release/v1.4.0").mkdir(parents=True)
        (sb / "release/v1.4.0/SHA256.json").write_text('{"v":"1.4.0"}\n', encoding="utf-8")
        subprocess.run([sys.executable, "-X", "utf8", str(CHECKER), "--root", str(sb), "--refresh-readonly-baseline"], check=True, capture_output=True)
        init_git_repo(sb)

        # Verify clean sandbox with untracked 软著材料/ + gitignored release/ passes R01
        ok_code, ok_data = run_checker(sb)
        if ok_code != 0:
            raise AssertionError(f"[R01 clean baseline] Expected 0 FAIL, got {ok_data['findings']}")

        with mutate_file(sb / "third_party/qt-notices/README.md", lambda p: p.write_text("tampered\n", encoding="utf-8")):
            code, data = run_checker_cli(sb)
            assert_rule_fails(code, data, "R01", "modified tracked third_party/ file")

        with mutate_file(sb / "Vendor/evil.txt", lambda p: (p.parent.mkdir(parents=True, exist_ok=True), p.write_text("x\n", encoding="utf-8"))):
            code, data = run_checker(sb)
            assert_rule_fails(code, data, "R01", "case-insensitive Vendor/ untracked file")

        with mutate_file(sb / "软著材料/doc.md", lambda p: p.write_text("tampered draft\n", encoding="utf-8")):
            code, data = run_checker(sb)
            assert_rule_fails(code, data, "R01", "modified untracked 软著材料/ file", "软著材料/")

        with mutate_file(sb / "release/v2.0.0/fake.zip", lambda p: (p.parent.mkdir(parents=True, exist_ok=True), p.write_bytes(b"zip"))):
            code, data = run_checker(sb)
            assert_rule_fails(code, data, "R01", "added file inside gitignored release/", "release/")

    print(f"ALL RED-FIRST CHECKS PASSED ({count}/{count} fault injections + clean baseline)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
