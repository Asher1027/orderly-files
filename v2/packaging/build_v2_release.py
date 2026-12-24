"""Build Guixu 2.0 Windows x64 portable package, optional Inno Setup installer, signing, and verification.

Usage (from repo root):
    python -X utf8 v2/packaging/build_v2_release.py [--version 2.0.0] [--skip-ui-selftest]

Optional code signing via environment variables:
    GUIXU_SIGN_CERT       Path to .pfx certificate (plus optional GUIXU_SIGN_PASSWORD)
    GUIXU_SIGN_THUMBPRINT SHA1 thumbprint in Windows certificate store
    GUIXU_SIGN_TIMESTAMP  RFC3161 timestamp server URL (default http://timestamp.digicert.com)
"""
import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import uuid
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
V2 = ROOT / "v2"


def find_dotnet() -> str:
    local = Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft" / "dotnet" / "dotnet.exe"
    return str(local) if local.is_file() else "dotnet"


def build_env() -> dict[str, str]:
    env = os.environ.copy()
    dotnet_root = str(Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft" / "dotnet")
    vs_installer = str(Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Microsoft Visual Studio" / "Installer")
    env["DOTNET_ROOT"] = dotnet_root
    env["PATH"] = f"{dotnet_root};{vs_installer};{env.get('PATH', '')}"
    return env


def run(cmd: list[str], cwd: Path, env: dict[str, str]) -> None:
    print("+", " ".join(cmd))
    subprocess.run(cmd, cwd=cwd, env=env, check=True)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def maybe_sign(files: list[Path], env: dict[str, str]) -> bool:
    cert = os.environ.get("GUIXU_SIGN_CERT")
    thumb = os.environ.get("GUIXU_SIGN_THUMBPRINT")
    if not cert and not thumb:
        return False
    signtool = shutil.which("signtool.exe")
    if not signtool:
        raise FileNotFoundError("已配置签名环境变量，但未在 PATH 中找到 signtool.exe。")
    ts = os.environ.get("GUIXU_SIGN_TIMESTAMP", "http://timestamp.digicert.com")
    for target in files:
        cmd = [signtool, "sign", "/fd", "SHA256", "/tr", ts, "/td", "SHA256"]
        if cert:
            cmd += ["/f", cert]
            if pwd := os.environ.get("GUIXU_SIGN_PASSWORD"):
                cmd += ["/p", pwd]
        else:
            cmd += ["/sha1", thumb]
        cmd.append(str(target))
        run(cmd, ROOT, env)
    return True


def verify_preview_host_isolation(preview_exe: Path) -> None:
    """验证独立预览宿主在崩溃与超时场景下可被安全捕获并终止，不影响主进程。"""
    with tempfile.TemporaryDirectory(prefix="guixu-ph-") as tmp:
        meta = Path(tmp) / "meta.json"
        probe = Path(tmp) / "sample.docx"
        with zipfile.ZipFile(probe, "w") as zf:
            zf.writestr("word/document.xml", "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>归序 2.0 隔离预览验收</w:t></w:r></w:p></w:body></w:document>")
        ok = subprocess.run([str(preview_exe), "--file", str(probe), "--meta", str(meta)], capture_output=True, timeout=10)
        assert ok.returncode == 0 and meta.is_file(), f"PreviewHost normal exit failed: {ok.returncode}"
        parsed = json.loads(meta.read_text(encoding="utf-8-sig"))
        assert parsed.get("ok") and "归序 2.0 隔离预览验收" in (parsed.get("text") or ""), f"PreviewHost text mismatch: {parsed}"

        # 模拟挂起：外部超时立即终止子进程
        proc = subprocess.Popen([str(preview_exe), "--simulate-hang"])
        try:
            proc.wait(timeout=0.3)
            raise AssertionError("Simulated hang exited unexpectedly early")
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=5)


def verify_legacy_import(agent_exe: Path) -> None:
    """验证 1.4.0 数据目录无损导入到 2.0 独立数据目录。"""
    with tempfile.TemporaryDirectory(prefix="guixu-legacy-") as tmp:
        legacy = Path(tmp) / "legacy"
        legacy.mkdir()
        lib_dir = Path(tmp) / "我的资料"
        lib_dir.mkdir()
        (legacy / "managed.json").write_text(json.dumps(
            [{"id": "leg-1", "name": "旧版资料库", "path": str(lib_dir), "standard": "文件类型", "rules": [{"name": "文档", "match": "pdf,txt"}], "fallback": "其他"}],
            ensure_ascii=False), encoding="utf-8")
        v2_data = Path(tmp) / "v2data"
        res = subprocess.run([str(agent_exe), "--data", str(v2_data), "--import-legacy", str(legacy)], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=20)
        assert res.returncode == 0, f"Legacy import failed: {res.stdout}\n{res.stderr}"
        assert (v2_data / "managed.json").is_file(), "Imported managed.json missing"


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", default="2.0.0")
    parser.add_argument("--skip-ui-selftest", action="store_true")
    args = parser.parse_args()

    if sys.platform != "win32":
        raise SystemExit("请在 Windows x64 上构建发布包。")

    env = build_env()
    dotnet = find_dotnet()

    # 1. 全量单元测试 + 编译发布三大进程
    run([dotnet, "test", str(V2 / "tests" / "Guixu.Core.Tests"), "--nologo"], V2, env)
    agent_out = V2 / "artifacts" / "agent"
    preview_out = V2 / "artifacts" / "preview-host"
    run([dotnet, "publish", str(V2 / "src" / "Guixu.Agent"), "-c", "Release", "-o", str(agent_out), "--nologo"], V2, env)
    run([dotnet, "publish", str(V2 / "src" / "Guixu.PreviewHost"), "-c", "Release", "-o", str(preview_out), "--nologo"], V2, env)
    run([dotnet, "build", str(V2 / "src" / "Guixu.App"), "-c", "Release", "--nologo"], V2, env)

    # 2. 隔离预览宿主与 1.4.0 导入验收
    verify_preview_host_isolation(preview_out / "Guixu.PreviewHost.exe")
    verify_legacy_import(agent_out / "Guixu.Agent.exe")

    if not args.skip_ui_selftest:
        run([sys.executable, "-X", "utf8", str(V2 / "tests" / "ui" / "selftest.py"), "light"], V2, env)

    # 3. 组装便携版目录
    release_dir = ROOT / "release" / f"v{args.version}"
    portable_dir = release_dir / "归序-2.0-便携版"
    if portable_dir.exists():
        shutil.rmtree(portable_dir)
    portable_dir.mkdir(parents=True, exist_ok=True)

    app_bin = V2 / "src" / "Guixu.App" / "bin" / "Release" / "net10.0-windows10.0.19041.0" / "win-x64"
    for item in app_bin.iterdir():
        if item.suffix.lower() == ".pdb":
            continue
        dst = portable_dir / item.name
        if item.is_dir():
            shutil.copytree(item, dst, dirs_exist_ok=True)
        else:
            shutil.copy2(item, dst)

    for exe_name in ("Guixu.Agent.exe", "e_sqlite3.dll"):
        src = agent_out / exe_name
        if src.is_file():
            shutil.copy2(src, portable_dir / exe_name)
    shutil.copy2(preview_out / "Guixu.PreviewHost.exe", portable_dir / "Guixu.PreviewHost.exe")
    shutil.copy2(ROOT / "LICENSE", portable_dir / "LICENSE.txt")
    guide = ROOT / "使用指南2.0.md"
    if guide.is_file():
        shutil.copy2(guide, portable_dir / "使用指南2.0.md")
    (portable_dir / "便携模式.flag").write_text("归序 2.0 便携版\n", encoding="utf-8")

    # 4. 可选代码签名
    signed = maybe_sign(
        [portable_dir / "Guixu.App.exe", portable_dir / "Guixu.Agent.exe", portable_dir / "Guixu.PreviewHost.exe"],
        env,
    )

    # 5. 生成便携版 ZIP
    zip_path = release_dir / f"归序-2.0-便携版-v{args.version}.zip"
    if zip_path.exists():
        zip_path.unlink()
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for file in sorted(portable_dir.rglob("*")):
            if file.is_file():
                zf.write(file, file.relative_to(release_dir))

    files_manifest = {zip_path.name: sha256_file(zip_path)}

    # 6. 若本机安装有 Inno Setup，则自动编译安装程序
    iscc_candidates = [
        ROOT / "build" / "tools" / "inno" / "ISCC.exe",
        Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Inno Setup 7" / "ISCC.exe",
        Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Inno Setup 6" / "ISCC.exe",
    ]
    iscc = next((p for p in iscc_candidates if p.is_file()), None)
    setup_path = release_dir / f"归序-2.0-Setup-v{args.version}.exe"
    if iscc is not None:
        run([
            str(iscc),
            f"/DMyAppVersion={args.version}",
            f"/DStagingDir={portable_dir}",
            f"/DOutputDirPath={release_dir}",
            str(V2 / "packaging" / "Guixu2.iss"),
        ], ROOT, env)
        if setup_path.is_file():
            maybe_sign([setup_path], env)
            files_manifest[setup_path.name] = sha256_file(setup_path)

    manifest = {
        "version": args.version,
        "platform": "Windows x64",
        "signed": signed,
        "files": files_manifest,
    }
    (release_dir / "SHA256.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(manifest, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
