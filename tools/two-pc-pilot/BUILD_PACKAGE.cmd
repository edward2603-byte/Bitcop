@echo off
chcp 65001 >nul
call "%~dp0BUILD_INSTALLER.cmd"
exit /b %errorlevel%
