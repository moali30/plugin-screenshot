@echo off
setlocal
title ScreenshotKeeper - Install
cd /d "%~dp0"

set "APPDIR=%LOCALAPPDATA%\ScreenshotKeeper"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo.
    echo [X] Could not find the C# compiler that comes with Windows ^(.NET Framework 4^).
    echo     It is built into Windows 10 and 11. On older Windows, install .NET Framework 4.8 first.
    echo.
    pause
    exit /b 1
)

echo.
echo  ScreenshotKeeper - installing...
echo.

rem Close the running copy (if any) so it can be replaced.
taskkill /im ScreenshotKeeper.exe /f >nul 2>&1
ping -n 2 127.0.0.1 >nul

if not exist "%APPDIR%" mkdir "%APPDIR%"

echo  [1/2] Building ScreenshotKeeper.exe ...
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:"%APPDIR%\ScreenshotKeeper.exe" /win32icon:src\app.ico /resource:src\app.ico,app.ico /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll src\*.cs
if errorlevel 1 (
    echo.
    echo [X] Build failed. Please send the messages above so it can be fixed.
    echo.
    pause
    exit /b 1
)

echo  [2/2] Creating the desktop shortcut and starting the app ...
start "" "%APPDIR%\ScreenshotKeeper.exe" --install

echo.
echo  Done!
echo   - Desktop icon : double-click it to open the app
echo   - Keyboard     : Ctrl+Alt+S opens it from anywhere
echo   - Ctrl+Alt+A   : shows copied Arabic text (from Claude etc.) the right way
echo   - Tray icon    : next to the clock, it keeps saving screenshots and copied text
echo.
echo  This window will close in a few seconds...
ping -n 8 127.0.0.1 >nul
endlocal
