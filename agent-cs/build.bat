@echo off
rem ==========================================================================
rem  LAN Agent C# build script (ASCII only, no chcp needed)
rem  Only requires .NET Framework 4.0 compiler bundled with Windows.
rem
rem  Every csc invocation is appended to build_log.txt so the full error list
rem  survives after the window closes.
rem ==========================================================================
cd /d "%~dp0"

set "LOG=%~dp0build_log.txt"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] .NET Framework 4.0 compiler not found.
    echo         Please install .NET Framework 4.0 or later.
    pause
    exit /b 1
)

echo === LAN Agent build === > "%LOG%"
echo date: %DATE% %TIME% >> "%LOG%"
echo compiler: %CSC% >> "%LOG%"
echo sources: >> "%LOG%"
for %%F in (Common.cs Extra.cs Agent.cs Tunnel.cs Client.cs Gui.cs GuiMain.cs) do (
    for %%A in ("%%F") do echo   %%F  %%~zA bytes  %%~tA >> "%LOG%"
)
echo. >> "%LOG%"

echo ============================================================
echo   LAN Agent C# build
echo ============================================================
echo   Compiler: %CSC%
echo   Log     : %LOG%
echo.

echo [1/3] Building LANAgent.exe ...
echo ---- [1/3] LANAgent.exe ---- >> "%LOG%"
"%CSC%" /target:exe /out:LANAgent.exe /nologo /optimize+ /codepage:65001 ^
    Common.cs Extra.cs Agent.cs Tunnel.cs ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll >> "%LOG%" 2>&1
if errorlevel 1 goto fail

echo [2/3] Building LANClient.exe ...
echo ---- [2/3] LANClient.exe ---- >> "%LOG%"
"%CSC%" /target:exe /out:LANClient.exe /nologo /optimize+ /codepage:65001 ^
    Common.cs Extra.cs Client.cs ^
    /r:System.dll /r:System.Windows.Forms.dll >> "%LOG%" 2>&1
if errorlevel 1 goto fail

echo [3/3] Building LANGui.exe ...
echo ---- [3/3] LANGui.exe ---- >> "%LOG%"
"%CSC%" /target:winexe /out:LANGui.exe /nologo /optimize+ /codepage:65001 ^
    Common.cs Gui.cs GuiMain.cs ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll >> "%LOG%" 2>&1
if errorlevel 1 goto fail

echo.
echo ============================================================
echo   Build OK
echo ============================================================
for %%F in (LANAgent.exe LANClient.exe LANGui.exe) do (
    if exist "%%F" (
        for %%A in ("%%F") do echo   %%F  %%~zA bytes  %%~tA
    ) else (
        echo   %%F  [MISSING]
    )
)
echo. >> "%LOG%"
echo BUILD OK >> "%LOG%"
echo.
echo   Log saved to: %LOG%
echo.
pause
exit /b 0

:fail
echo. >> "%LOG%"
echo BUILD FAILED >> "%LOG%"
echo.
echo ============================================================
echo   [FAILED] compile error -- full log follows
echo ============================================================
type "%LOG%"
echo.
echo   Log also saved to: %LOG%
echo   Send build_log.txt to the assistant.
echo.
pause
exit /b 1
