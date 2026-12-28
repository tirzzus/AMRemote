@echo off
REM ============================================================
REM  AMRemote - One-click installer
REM  Installs server to %%LOCALAPPDATA%%\AMRemote + firewall rule
REM ============================================================
setlocal EnableDelayedExpansion

echo.
echo  ============================================
echo   AMRemote - Apple Music Remote  Installer
echo  ============================================
echo.

REM Request admin (needed for firewall rule)
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo  [*] Requesting administrator privileges...
    powershell -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

set "INSTALL_DIR=%LOCALAPPDATA%\AMRemote"
set "SRC_DIR=%~dp0..\Server\publish"

if not exist "%SRC_DIR%\AMRemote.exe" (
    echo  [ERROR] AMRemote.exe not found. Run scripts\build.bat first.
    pause
    exit /b 1
)

echo  [1/5] Copying files to %INSTALL_DIR% ...
if not exist "%INSTALL_DIR%" mkdir "%INSTALL_DIR%"
xcopy /E /I /Y "%SRC_DIR%\*" "%INSTALL_DIR%\" >nul

echo  [2/5] Cleaning old firewall rules ...
netsh advfirewall firewall delete rule name="AMRemote" >nul 2>&1

echo  [3/5] Adding firewall rule (TCP 8675) ...
netsh advfirewall firewall add rule name="AMRemote" dir=in action=allow protocol=TCP localport=8675 >nul
if %errorlevel% equ 0 (
    echo        Firewall rule added.
) else (
    echo        [WARN] Firewall rule failed. Add TCP 8675 manually.
)

echo  [4/5] Creating shortcuts (Desktop / Start Menu / Startup) ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$exe='%INSTALL_DIR%\AMRemote.exe'; $icon='%INSTALL_DIR%\app.ico'; $wd='%INSTALL_DIR%'; $ws = New-Object -ComObject WScript.Shell; $folders = @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Startup')); foreach ($f in $folders) { $lnk = $ws.CreateShortcut((Join-Path $f 'AMRemote.lnk')); $lnk.TargetPath = $exe; $lnk.Arguments = '--minimized'; $lnk.WorkingDirectory = $wd; $lnk.IconLocation = $icon; $lnk.Description = 'AMRemote - Apple Music Remote'; $lnk.Save() }; Write-Host '        Shortcuts created.'"

echo  [5/5] Registering auto-launch task (starts with Apple Music) ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$exe='%INSTALL_DIR%\AMRemote.exe'; $workdir='%INSTALL_DIR%'; $xml='<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><RegistrationInfo><Description>Apple Music start auto launch AMRemote</Description></RegistrationInfo><Triggers><EventTrigger><Enabled>true</Enabled><Subscription>&lt;QueryList&gt;&lt;Query Id=\"0\" Path=\"System\"&gt;&lt;Select Path=\"System\"&gt;*[System[Provider[@Name=''Microsoft-Windows-Kernel-Process''] and (EventID=1)]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription></EventTrigger></Triggers><Principals><Principal id=\"Author\"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals><Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>false</StartWhenAvailable><RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><Hidden>false</Hidden><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>7</Priority></Settings><Actions Context=\"Author\"><Exec><Command>' + $exe + '</Command><Arguments>--minimized</Arguments><WorkingDirectory>' + $workdir + '</WorkingDirectory></Exec></Actions></Task>'; $xml | Out-File -FilePath \"$env:TEMP\amremote_task.xml\" -Encoding Unicode; Register-ScheduledTask -TaskName 'AMRemote-AutoStart' -Xml (Get-Content \"$env:TEMP\amremote_task.xml\" -Raw) -Force | Out-Null; Write-Host '        Scheduled task registered.'"

echo.
echo  ============================================
echo   Installation complete!
echo  ============================================
echo   Server dir   : %INSTALL_DIR%
echo   Auto-launch  : starts with Apple Music
echo   Firewall     : TCP 8675 allowed
echo.
echo   Open Apple Music, then AMRemote starts automatically.
echo   In iPhone Safari open http://PC-IP:8675 and pair with PIN.
echo.
pause
