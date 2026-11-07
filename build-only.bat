@echo off
setlocal enabledelayedexpansion

:: Detect project directory
set "PROJECT_ROOT=%~dp0"
cd /d "%PROJECT_ROOT%"

echo ===================================================
echo   Windows 11 Dynamic Island - Build and Test Only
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
        exit /b 1
    )
)

:: 1. Build the complete solution in Release configuration
echo.
echo [1/2] Building DynamicIsland.sln in Release configuration...
dotnet build -c Release DynamicIsland.sln
if %errorlevel% neq 0 (
    echo.
    echo ===================================================
    echo [ERROR] Build failed with exit code %errorlevel%.
    echo ===================================================
    exit /b %errorlevel%
)

:: 2. Run existing unit tests
echo.
echo [2/2] Running Unit Test Suite...
dotnet test -c Release --no-build DynamicIsland.sln
if %errorlevel% neq 0 (
    echo.
    echo ===================================================
    echo [ERROR] Unit test suite failed with exit code %errorlevel%.
    echo ===================================================
    exit /b %errorlevel%
)

echo.
echo ===================================================
echo [SUCCESS] Solution built cleanly and all tests passed.
echo ===================================================
