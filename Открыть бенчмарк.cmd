@echo off
cd /d "%~dp0"
where python >nul 2>nul
if errorlevel 1 (
  echo Python was not found. Install Python and try again.
  pause
  exit /b 1
)
python -B Benchmark\viewer_server.py
if errorlevel 1 pause
