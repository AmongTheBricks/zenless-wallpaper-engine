@echo off
setlocal
cd /d "%~dp0"

if exist dist (
    rmdir /s /q dist
    if exist dist (
        echo Failed to delete the existing dist folder.>&2
        exit /b 1
    )
)

set "PUBLISH_ARGS=-c Release -o dist --nologo"

if /i "%~1"=="selfcontained" (
    set "PUBLISH_ARGS=-c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist --nologo"
)

dotnet publish src\ZenlessWallpaper\ZenlessWallpaper.csproj %PUBLISH_ARGS%
exit /b %ERRORLEVEL%
