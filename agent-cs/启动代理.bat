@echo off
rem ==========================================================================
rem  LAN Agent launcher (ASCII only for maximum compatibility)
rem  Double-click to start. All data stays next to this file.
rem ==========================================================================
cd /d "%~dp0"
title LAN Agent

echo ============================================================
echo   LAN Agent Launcher
echo ============================================================
echo.
echo   [1] Read-only mode   (recommended: view only)
echo   [2] Read-only + exec (whitelisted commands)
echo   [3] Full mode        (exec + file write)
echo   [4] Custom port
echo   [5] Regenerate token
echo   [6] Open firewall    (needs admin, one time)
echo   [7] Delete firewall rule (needs admin)
echo   [8] Launch GUI client
echo.
set /p choice=Select [1-8, default 1]: 

if "%choice%"=="2" goto exec
if "%choice%"=="3" goto full
if "%choice%"=="4" goto custom
if "%choice%"=="5" goto newtoken
if "%choice%"=="6" goto openfw
if "%choice%"=="7" goto delfw
if "%choice%"=="8" goto gui

:readonly
echo.
echo Starting in READ-ONLY mode...
LANAgent.exe
goto end

:exec
echo.
echo Starting with command execution enabled (whitelist enforced).
LANAgent.exe --allow-exec
goto end

:full
echo.
echo Starting in FULL mode (exec + write).
LANAgent.exe --allow-exec --allow-write
goto end

:custom
set /p port=Port number (default 8765):
if "%port%"=="" set port=8765
LANAgent.exe --port %port%
goto end

:newtoken
echo.
echo Regenerating token...
if exist agent_token.txt del agent_token.txt
LANAgent.exe --new-token
goto end

:openfw
echo.
echo This requires administrator privileges.
echo If it fails, right-click this file and choose "Run as administrator".
LANAgent.exe --open-firewall
goto end

:delfw
echo.
echo This requires administrator privileges.
LANAgent.exe --delete-firewall
goto end

:gui
echo.
echo Launching GUI client...
start "" LANGui.exe
goto end

:end
echo.
echo Service stopped. Delete this folder to remove all traces.
pause
