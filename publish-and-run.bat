@echo off
setlocal enabledelayedexpansion

:: 1. Automatically detect the project directory
set "PROJECT_ROOT=%~dp0"
cd /d "%PROJECT_ROOT%"

echo ===================================================
echo   Windows 11 Dynamic Island - Publish and Run
echo ===================================================
echo Project Root: %PROJECT_ROOT%

:: Ensure dotnet is in PATH
where dotnet >nul 2>nul
if %errorlevel% neq 0 (
    if exist "%LOCALAPPDATA%\dotnet\dotnet.exe" (
        set "PATH=%LOCALAPPDATA%\dotnet;%PATH%"
    ) else if exist "C:\Program Files\dotnet\dotnet.exe" (
        set "PATH=C:\Program Files\dotnet;%PATH%"
    ) else (
        echo [ERROR] .NET SDK dotnet.exe could not be located in PATH.
        echo Please ensure .NET 8 SDK is installed.
        pause
        exit /b 1
    )
)

:: 2. Stop any existing DynamicIsland.exe process
echo.
echo [1/3] Stopping any running DynamicIsland.exe process...
taskkill /F /IM DynamicIsland.exe >nul 2>&1
ping 127.0.0.1 -n 2 >nul

:: 3. Publish the latest source code
echo.
echo [2/3] Publishing Release build (win-x64, self-contained)...
dotnet publish src\DynamicIsland.App\DynamicIsland.App.csproj -c Release -r win-x64 --self-contained true

:: 4. & 5. Check whether publishing succeeded
if %errorlevel% neq 0 (
    echo.
    echo ===================================================
    echo [ERROR] Publishing failed with exit code %errorlevel%.
    echo Please resolve the build errors above.
    echo ===================================================
    pause
    exit /b %errorlevel%
)

:: 6. & 7. Set working directory to publish folder and launch executable
set "PUBLISH_DIR=%PROJECT_ROOT%src\DynamicIsland.App\bin\Release\net8.0-windows10.0.22621.0\win-x64\publish"

if not exist "%PUBLISH_DIR%\DynamicIsland.exe" (
    echo.
    echo [ERROR] Published executable not found at:
    echo "%PUBLISH_DIR%\DynamicIsland.exe"
    pause
    exit /b 1
)

echo.
echo [3/3] Launching Dynamic Island from publish directory...
echo Executable: %PUBLISH_DIR%\DynamicIsland.exe
echo Working Directory: %PUBLISH_DIR%
cd /d "%PUBLISH_DIR%"
start "" "DynamicIsland.exe"
cd /d "%PROJECT_ROOT%"

echo.
echo ===================================================
echo [SUCCESS] Dynamic Island successfully published and launched.
echo ===================================================
