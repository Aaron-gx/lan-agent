# -*- coding: utf-8 -*-
"""
LAN Agent 打包脚本 —— 生成独立 exe（无需 Python 环境）

用法：
    python build_exe.py

产物：
    dist\\LAN_Agent.exe   —— 服务端（被调试的机器上运行）
    dist\\LAN_Client.exe  —— 客户端（发起查询的机器上运行）
"""
import os
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DIST = os.path.join(HERE, "dist")
BUILD = os.path.join(HERE, "build")

# 清理旧产物
for d in (DIST, BUILD):
    if os.path.isdir(d):
        shutil.rmtree(d, ignore_errors=True)

common_args = [
    sys.executable, "-m", "PyInstaller",
    "--onefile",              # 单文件 exe
    "--clean",
    "--noconfirm",
    "--distpath", DIST,
    "--workpath", BUILD,
    "--specpath", BUILD,
]

# ---------------------------------------------------------------- 服务端
print("=" * 60)
print("打包 LAN_Agent.exe（服务端）")
print("=" * 60)

agent_args = common_args + [
    "--name", "LAN_Agent",
    # 隐式导入：截图用的 Pillow
    "--hidden-import", "PIL",
    "--hidden-import", "PIL.ImageGrab",
    "--hidden-import", "PIL.Image",
    # 控制台程序（需要看令牌和日志）
    "--console",
    os.path.join(HERE, "agent.py"),
]
r = subprocess.run(agent_args, cwd=HERE)
if r.returncode != 0:
    print("[失败] LAN_Agent 打包失败")
    sys.exit(1)

# ---------------------------------------------------------------- 客户端
print()
print("=" * 60)
print("打包 LAN_Client.exe（客户端）")
print("=" * 60)

client_args = common_args + [
    "--name", "LAN_Client",
    "--console",
    os.path.join(HERE, "client.py"),
]
r = subprocess.run(client_args, cwd=HERE)
if r.returncode != 0:
    print("[失败] LAN_Client 打包失败")
    sys.exit(1)

# ---------------------------------------------------------------- 汇总
print()
print("=" * 60)
print("打包完成")
print("=" * 60)
for name in ("LAN_Agent.exe", "LAN_Client.exe"):
    p = os.path.join(DIST, name)
    if os.path.exists(p):
        size = os.path.getsize(p) / 1024 / 1024
        print(f"  {name:20s} {size:6.1f} MB  -> {p}")
    else:
        print(f"  {name:20s} [缺失]")
print()
print("提示：exe 首次运行会在同目录生成 agent_token.txt（服务端）")
