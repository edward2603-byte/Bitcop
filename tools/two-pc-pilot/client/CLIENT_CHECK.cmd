@echo off
chcp 65001 >nul
powershell.exe -NoProfile -File "%~dp0CLIENT_CHECK.ps1"
if errorlevel 1 echo Проверка не завершена. Подробности приведены выше.
pause
