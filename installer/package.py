"""Assemble an allow-listed, private-data-free Windows installation payload (APM Inactive Automation)."""
from pathlib import Path
import argparse
import hashlib
import importlib.metadata
import json
import shutil
import sysconfig
import zipfile

PYTHON_EMBED_SHA256 = "ad4961a479dedbeb7c7d113253f8db1b1935586b73c27488712beec4f2c894e6"

# The in-app "start with Windows" setting launches <app>\Start.cmd. The source Start.cmd needs the
# .NET SDK, so the installed copy is a runtime-only launcher for the hidden supervisor.
START_CMD = ('@echo off\r\nstart "" /b powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden '
             '-File "%~dp0Start-Supervisor.ps1" -NoBrowser\r\n').encode("ascii")


def copy_application_files(source: Path, destination: Path) -> None:
    source, destination = Path(source), Path(destination)
    destination.mkdir(parents=True, exist_ok=True)
    for directory in ("wwwroot", "workers"):
        src = source / directory
        if src.exists():
            shutil.copytree(src, destination / directory, dirs_exist_ok=True,
                            ignore=shutil.ignore_patterns("__pycache__", "*.pyc", "test_*.py"))
    shutil.copy2(source / "Start-Supervisor.ps1", destination / "Start-Supervisor.ps1")
    (destination / "Start.cmd").write_bytes(START_CMD)
    settings = json.loads((source / "appsettings.json").read_text(encoding="utf-8"))
    settings["Monitor"]["PythonExecutable"] = "runtime\\python\\python.exe"
    (destination / "appsettings.json").write_text(json.dumps(settings, indent=2), encoding="utf-8")


def add_python_runtime(archive: Path, destination: Path, site_packages: Path) -> None:
    if hashlib.sha256(archive.read_bytes()).hexdigest() != PYTHON_EMBED_SHA256:
        raise ValueError("Python embeddable archive does not match the expected SHA-256.")
    runtime = destination / "runtime" / "python"
    runtime.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(archive) as z:
        z.extractall(runtime)
    # ..\..\workers: the workers folder sits two levels above runtime\python.
    (runtime / "python314._pth").write_text("python314.zip\n.\n..\\..\\workers\nLib\\site-packages\nimport site\n", encoding="utf-8")
    target = runtime / "Lib" / "site-packages"
    target.mkdir(parents=True, exist_ok=True)
    for package in ("playwright", "pyee", "greenlet", "openpyxl", "et_xmlfile"):
        shutil.copytree(site_packages / package, target / package,
                        ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
    shutil.copy2(site_packages / "typing_extensions.py", target / "typing_extensions.py")
    for distribution in ("playwright", "pyee", "greenlet", "openpyxl", "et_xmlfile", "typing_extensions"):
        metadata = Path(importlib.metadata.distribution(distribution)._path)
        shutil.copytree(metadata, target / metadata.name)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--payload", type=Path, required=True)
    parser.add_argument("--desktop", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--python-archive", type=Path, required=True)
    args = parser.parse_args()
    if args.payload.exists() and any(args.payload.iterdir()):
        raise SystemExit("Payload directory must be new and empty.")
    copy_application_files(args.source, args.payload)
    shutil.copytree(args.desktop, args.payload, dirs_exist_ok=True)
    (args.payload / "ApmIa.Desktop.exe").rename(args.payload / "APM-IA.exe")
    shutil.copytree(args.server, args.payload / "server")
    shutil.copy2(args.source / "installer" / "README-Installed.txt", args.payload / "README-Installed.txt")
    add_python_runtime(args.python_archive, args.payload, Path(sysconfig.get_paths()["purelib"]))


if __name__ == "__main__":
    main()
