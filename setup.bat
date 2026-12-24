@echo off
rem Opened inside the ZIP, Windows unpacks this one file alone.
if not exist "%~dp0setup.ps1" (
    echo setup.ps1 is not beside this file. Unpack the whole ZIP into a folder first and start setup.bat there.
    pause
    exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup.ps1" %*
set "RESULT=%ERRORLEVEL%"
pause
exit /b %RESULT%
