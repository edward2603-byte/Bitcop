@echo off
chcp 65001 >nul
cd /d "%~dp0..\.."
where dotnet >nul 2>&1
if errorlevel 1 (echo Требуется .NET SDK 10. & pause & exit /b 1)
where npm >nul 2>&1
if errorlevel 1 (echo Требуется Node.js и npm. & pause & exit /b 1)
dotnet run --project tools\two-pc-pilot\Builder\WorkControl.PilotBuilder.csproj -c Release
if errorlevel 1 (echo Сборка не завершена. & pause & exit /b 1)
pause
