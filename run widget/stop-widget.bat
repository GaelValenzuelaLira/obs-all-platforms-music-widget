@echo off
setlocal EnableExtensions

tasklist /FI "IMAGENAME eq widget-server.exe" 2>nul | find /I "widget-server.exe" >nul
if errorlevel 1 (
    echo Widget server is not running.
) else (
    taskkill /F /IM widget-server.exe >nul 2>&1
    echo Widget server stopped.
)

if /I not "%~1"=="--silent" ping -n 2 127.0.0.1 >nul
exit /b 0
