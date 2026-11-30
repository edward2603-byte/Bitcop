@echo off
chcp 65001 >nul
powershell.exe -NoProfile -File "%~dp0SERVER_PRECHECK.ps1"
if errorlevel 1 echo Проверка не завершена. Проверьте сообщение выше и разрешённый способ запуска скриптов в вашей организации.
pause
