@echo off
chcp 65001 >nul
setlocal
set "LAUNCHER=%~dp0..\..\release\two-pc-pilot\server-launcher\WorkControl.PilotServerLauncher.exe"
if not exist "%LAUNCHER%" (
  echo Запускатель сервера не найден. Сначала необходимо собрать серверный пакет.
  pause
  exit /b 1
)
start "" "%LAUNCHER%"
