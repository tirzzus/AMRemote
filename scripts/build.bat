@echo off
REM Build script: requires .NET 8 SDK (or portable SDK with DOTNET_ROOT set)
setlocal
cd /d "%~dp0..\Server"
dotnet publish -c Release -o publish
if %errorlevel% equ 0 (
    echo.
    echo Build complete. Output in Server\publish\
    echo Run scripts\install.bat to install.
)
pause
