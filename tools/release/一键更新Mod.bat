@echo off
chcp 65001 >nul
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0start_host_listen.ps1" -Mode update %*
set "EXIT_CODE=%ERRORLEVEL%"
if "%EXIT_CODE%"=="0" (
    echo.
    pause
) else (
    echo.
    echo [Error] Update exited with code %EXIT_CODE%.
    pause
)
endlocal & exit /b %EXIT_CODE%
