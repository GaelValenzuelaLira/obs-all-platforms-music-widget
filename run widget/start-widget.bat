@echo off
setlocal EnableExtensions

set "RUN_DIR=%~dp0"
if "%RUN_DIR:~-1%"=="\" set "RUN_DIR=%RUN_DIR:~0,-1%"
for %%I in ("%RUN_DIR%\..") do set "ROOT=%%~fI"

set "BIN_DIR=%RUN_DIR%\.bin"
set "EXE_PATH=%BIN_DIR%\widget-server.exe"
set "SIG_FILE=%BIN_DIR%\server.sig"
set "SERVER_CS=%ROOT%\server.cs"

set "SILENT=0"
if /I "%~1"=="--silent" set "SILENT=1"

if not exist "%SERVER_CS%" (
    echo [ERROR] server.cs not found in "%ROOT%".
    if "%SILENT%"=="0" pause
    exit /b 1
)

for %%A in ("%SERVER_CS%") do set "SRC_SIG=%%~tA_%%~zA"
set "BUILT_SIG="
if exist "%SIG_FILE%" set /p BUILT_SIG=<"%SIG_FILE%"

set "NEED_BUILD=0"
if not exist "%EXE_PATH%" set "NEED_BUILD=1"
if not "%SRC_SIG%"=="%BUILT_SIG%" set "NEED_BUILD=1"

if "%NEED_BUILD%"=="0" goto :launch

set "FW_DIR=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW_DIR%\csc.exe" set "FW_DIR=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
if not exist "%FW_DIR%\csc.exe" (
    echo [ERROR] .NET Framework 4 compiler ^(csc.exe^) was not found on this PC.
    if "%SILENT%"=="0" pause
    exit /b 1
)

set "WINMETA=%WINDIR%\System32\WinMetadata"
if not exist "%WINMETA%\Windows.Media.winmd" set "WINMETA=%WINDIR%\Sysnative\WinMetadata"
if not exist "%WINMETA%\Windows.Media.winmd" (
    echo [ERROR] Windows 10/11 WinMetadata files were not found.
    if "%SILENT%"=="0" pause
    exit /b 1
)

taskkill /F /IM widget-server.exe >nul 2>&1
if not exist "%BIN_DIR%" mkdir "%BIN_DIR%"

if "%SILENT%"=="0" echo Building lightweight local widget server...
"%FW_DIR%\csc.exe" /nologo /optimize+ /t:winexe /out:"%EXE_PATH%" ^
    /r:"%FW_DIR%\System.Runtime.dll" ^
    /r:"%WINMETA%\Windows.Media.winmd" ^
    /r:"%WINMETA%\Windows.Foundation.winmd" ^
    /r:"%WINMETA%\Windows.Storage.winmd" ^
    "%SERVER_CS%"

if errorlevel 1 (
    echo [ERROR] Failed to compile server.cs.
    if "%SILENT%"=="0" pause
    exit /b 1
)

>"%SIG_FILE%" echo %SRC_SIG%

:launch
tasklist /FI "IMAGENAME eq widget-server.exe" 2>nul | find /I "widget-server.exe" >nul
if errorlevel 1 (
    start "" /D "%ROOT%" "%EXE_PATH%"
    if "%SILENT%"=="0" echo Widget server started in the background ^(http://127.0.0.1:4123^).
) else (
    if "%SILENT%"=="0" echo Widget server is already running ^(http://127.0.0.1:4123^).
)

exit /b 0
