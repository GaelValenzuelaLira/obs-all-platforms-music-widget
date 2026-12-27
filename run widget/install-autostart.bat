@echo off
setlocal EnableExtensions

set "RUN_DIR=%~dp0"
if "%RUN_DIR:~-1%"=="\" set "RUN_DIR=%RUN_DIR:~0,-1%"
for %%I in ("%RUN_DIR%\..") do set "ROOT=%%~fI"

call "%RUN_DIR%\start-widget.bat" --silent
if errorlevel 1 (
    echo [ERROR] Could not build or start widget-server.exe.
    pause
    exit /b 1
)

set "WIDGET_EXE=%RUN_DIR%\.bin\widget-server.exe"
set "WIDGET_ROOT=%ROOT%"
set "WIDGET_LNK=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\OBS Music Widget.lnk"

powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ^
    "$ws = New-Object -ComObject WScript.Shell; $sc = $ws.CreateShortcut($env:WIDGET_LNK); $sc.TargetPath = $env:WIDGET_EXE; $sc.WorkingDirectory = $env:WIDGET_ROOT; $sc.Description = 'OBS Local Music Widget Server'; $sc.Save()"

if errorlevel 1 (
    echo [ERROR] Failed to create Windows Startup shortcut.
    pause
    exit /b 1
)

echo Autostart enabled! The widget server is now running and will start silently with Windows.
echo OBS Browser Source URL: http://127.0.0.1:4123
pause
exit /b 0
