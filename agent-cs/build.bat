@echo off
rem ==========================================================================
rem  LAN Agent C# build script (ASCII only, no chcp needed)
rem  Only requires .NET Framework 4.0 compiler bundled with Windows.
rem ==========================================================================
cd /d "%~dp0"

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] .NET Framework 4.0 compiler not found.
    echo         Please install .NET Framework 4.0 or later.
    pause
    exit /b 1
)

echo ============================================================
echo   LAN Agent C# build
echo ============================================================
echo   Compiler: %CSC%
echo.

echo [1/3] Building LANAgent.exe ...
"%CSC%" /target:exe /out:LANAgent.exe /nologo /optimize+ ^
    Common.cs Agent.cs Tunnel.cs ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
if errorlevel 1 goto fail

echo [2/3] Building LANClient.exe ...
"%CSC%" /target:exe /out:LANClient.exe /nologo /optimize+ ^
    Common.cs Client.cs ^
    /r:System.dll
if errorlevel 1 goto fail

echo [3/3] Building LANGui.exe ...
"%CSC%" /target:winexe /out:LANGui.exe /nologo /optimize+ ^
    Common.cs Gui.cs GuiMain.cs ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
if errorlevel 1 goto fail

echo.
echo ============================================================
echo   Build OK
echo ============================================================
for %%F in (LANAgent.exe LANClient.exe LANGui.exe) do (
    if exist "%%F" (
        for %%A in ("%%F") do echo   %%F  %%~zA bytes
    ) else (
        echo   %%F  [MISSING]
    )
)
echo.
pause
exit /b 0

:fail
echo.
echo [FAILED] compile error, see messages above.
pause
exit /b 1
