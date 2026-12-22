@echo off
chcp 65001 >nul
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0start_dedicated_server_wizard.ps1" %*
set "EXIT_CODE=%ERRORLEVEL%"
if not "%EXIT_CODE%"=="0" (
    echo.
    echo [Error] Script exited with code %EXIT_CODE%.
    pause
)
endlocal & exit /b %EXIT_CODE%
