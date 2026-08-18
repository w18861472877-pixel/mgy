@echo off
title Finance Analysis System Restarter
set "RESTARTER=%~dp0tools\restart_finance_system.ps1"
C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%RESTARTER%" %*
set "EXIT_CODE=%ERRORLEVEL%"
if not "%EXIT_CODE%"=="0" (
  echo.
  echo Restart failed. Please take a screenshot of this window.
  pause
)
exit /b %EXIT_CODE%
