@echo off
setlocal
cd /d "%~dp0"
dotnet run --project src\ZenlessWallpaper -- %*
exit /b %ERRORLEVEL%
