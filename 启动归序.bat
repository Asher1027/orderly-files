@echo off
cd /d "%~dp0"
if exist ".build-venv\Scripts\python.exe" (
  ".build-venv\Scripts\python.exe" entry.py
) else (
  python entry.py
)
if errorlevel 1 pause
