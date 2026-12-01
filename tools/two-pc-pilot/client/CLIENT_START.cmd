@echo off
chcp 65001 >nul
setlocal
set "WORKCONTROL_SYNTHETIC_PILOT=1"
set "WORKCONTROL_REAL_PILOT="
set "WORKCONTROL_API_URL=https://workcontrol-pilot.test:27520"
if not exist "%~dp0agent\WorkControl.Agent.exe" (
  echo Пакет агента не найден. Распакуйте клиентский архив полностью.
  pause
  exit /b 1
)
start "" "%~dp0agent\WorkControl.Agent.exe"
