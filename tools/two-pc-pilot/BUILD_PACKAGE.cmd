@echo off
chcp 65001 >nul
powershell.exe -NoProfile -File "%~dp0BUILD_PACKAGE.ps1"
if errorlevel 1 echo Сборка не завершена. Проверьте сообщение выше и разрешённый способ запуска скриптов в вашей организации.
pause
