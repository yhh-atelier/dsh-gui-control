@echo off
rem Double-click entry point: rewrite cordis.patch.yml for this machine, then pause.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
if errorlevel 1 (
  echo.
  echo Install failed. See the message above.
)
echo.
pause
