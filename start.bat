@echo off
rem Builds and starts the four servers (Release, as an operator runs them).
cd /d "%~dp0"

dotnet build -c Release
if errorlevel 1 (
    echo.
    echo The build failed. If the server is still running, close its windows first.
    pause
    exit /b 1
)

rem The built server is started itself: Windows ends "dotnet run" and the server under it at once when the window is closed,
rem and the server could not save its characters.
rem Windows Terminal when it is there, else a window per server. cmd /k keeps the window open, so a reason to stop stays readable.
where wt >nul 2>&1
if errorlevel 1 (set "TERMINAL=") else (set "TERMINAL=wt")
rem Windows Terminal takes a ; in the folder's name for the end of a command.
set "HERE=%~dp0"
if not "%HERE:;=%"=="%HERE%" set "TERMINAL="

if defined TERMINAL (
    wt -w maple2 -d "%~dp0Maple2.Server.World" --title "World Server" cmd /k dotnet bin\Release\net8.0\Maple2.Server.World.dll
) else (
    start "World Server" /d "%~dp0Maple2.Server.World" cmd /k dotnet bin\Release\net8.0\Maple2.Server.World.dll
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\windows\wait-world.ps1"
if errorlevel 1 (
    pause
    exit /b 1
)

if defined TERMINAL (
    wt -w maple2 nt -d "%~dp0Maple2.Server.Login" --title "Login Server" cmd /k dotnet bin\Release\net8.0\Maple2.Server.Login.dll ; ^
    nt -d "%~dp0Maple2.Server.Web" --title "Web Server" cmd /k dotnet bin\Release\net8.0\Maple2.Server.Web.dll ; ^
    nt -d "%~dp0Maple2.Server.Game" --title "Game Server" cmd /k dotnet bin\Release\net8.0\Maple2.Server.Game.dll
) else (
    start "Login Server" /d "%~dp0Maple2.Server.Login" cmd /k dotnet bin\Release\net8.0\Maple2.Server.Login.dll
    start "Web Server" /d "%~dp0Maple2.Server.Web" cmd /k dotnet bin\Release\net8.0\Maple2.Server.Web.dll
    start "Game Server" /d "%~dp0Maple2.Server.Game" cmd /k dotnet bin\Release\net8.0\Maple2.Server.Game.dll
)
