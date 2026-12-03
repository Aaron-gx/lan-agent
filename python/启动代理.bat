@echo off
chcp 65001 >nul
title LAN Agent - 局域网调试代理
cd /d "%~dp0"

echo ============================================================
echo   LAN Agent 启动器
echo ============================================================
echo.
echo   [1] 只读模式（推荐，只能看不能改）
echo   [2] 只读 + 允许执行命令（白名单：python/git/cmd/powershell 等）
echo   [3] 自定义端口
echo   [4] 重新生成令牌
echo.
set /p choice=请选择 [1-4，回车默认 1]:

if "%choice%"=="2" goto exec
if "%choice%"=="3" goto custom
if "%choice%"=="4" goto newtoken

:readonly
python agent.py
goto end

:exec
echo.
echo 已启用命令执行（受白名单限制，所有操作会记录到 agent_audit.log）
python agent.py --allow-exec
goto end

:custom
set /p port=输入端口号（默认 8765）:
if "%port%"=="" set port=8765
python agent.py --port %port%
goto end

:newtoken
python agent.py --new-token
goto end

:end
echo.
pause
