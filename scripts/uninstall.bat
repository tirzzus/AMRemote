@echo off
REM ============================================================
REM  AMRemote - Uninstaller
REM ============================================================
setlocal EnableDelayedExpansion

echo.
echo  ============================================
echo   AMRemote - Uninstaller
echo  ============================================
echo.

net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

echo  [1/5] Stopping server process ...
taskkill /F /IM AMRemote.exe >nul 2>&1

echo  [2/5] Removing auto-launch task ...
powershell -NoProfile -Command "Unregister-ScheduledTask -TaskName 'AMRemote-AutoStart' -Confirm:$false -ErrorAction SilentlyContinue" >nul 2>&1

echo  [3/5] Removing auto-start (legacy registry) ...
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v AMRemote /f >nul 2>&1

echo  [4/5] Removing firewall rule ...
netsh advfirewall firewall delete rule name="AMRemote" >nul 2>&1

echo  [5/5] Deleting program files ...
rmdir /S /Q "%LOCALAPPDATA%\AMRemote" 2>nul
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\AMRemote.lnk" 2>nul

echo.
echo  Uninstall complete.
echo  Pairing config (PIN) remains at %%APPDATA%%\AMRemote\config.json
echo  Delete that folder manually to fully reset.
echo.
pause
