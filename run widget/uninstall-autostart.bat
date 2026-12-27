@echo off
setlocal EnableExtensions

set "WIDGET_LNK=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\OBS Music Widget.lnk"

if exist "%WIDGET_LNK%" (
    del /F /Q "%WIDGET_LNK%"
    echo Autostart disabled ^(Startup shortcut removed^).
) else (
    echo Autostart is not currently installed.
)

echo Tip: Run stop-widget.bat if you also want to stop the server right now.
pause
exit /b 0
