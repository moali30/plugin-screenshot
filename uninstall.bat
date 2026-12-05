@echo off
setlocal
title ScreenshotKeeper - Uninstall
set "APPDIR=%LOCALAPPDATA%\ScreenshotKeeper"

echo.
echo  ScreenshotKeeper - uninstalling...
echo.

taskkill /im ScreenshotKeeper.exe /f >nul 2>&1
ping -n 2 127.0.0.1 >nul

rem Removes the desktop / start menu shortcuts and the "start with Windows" entry.
if exist "%APPDIR%\ScreenshotKeeper.exe" start "" /wait "%APPDIR%\ScreenshotKeeper.exe" --uninstall

echo.
choice /c YN /m " Also delete ALL your saved screenshots and texts"
if errorlevel 2 goto keep

rmdir /s /q "%APPDIR%"
echo.
echo  Removed the app and all saved screenshots and texts.
goto end

:keep
del /q "%APPDIR%\ScreenshotKeeper.exe" >nul 2>&1
echo.
echo  Removed the app. Your screenshots and texts are still here:
echo    %APPDIR%

:end
echo.
pause
endlocal
