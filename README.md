# LAN Agent —— 局域网/公网远程查看与调试工具 v2.1

> 完整使用手册见 [docs/README-完整手册.md](docs/README-完整手册.md)
> v2.0 → v2.1 改了什么见 [docs/升级说明-v2.1.md](docs/升级说明-v2.1.md)

## 快速使用

### 目标机（要被查看的电脑）—— 只拷一个文件
```
agent-cs\LANAgent.exe        (~50 KB)
```
双击 = 局域网只读模式。加权限 / 公网模式：
```cmd
LANAgent.exe --allow-all
LANAgent.exe --mode tunnel --relay relay.example.com:8800 --relay-key <密钥> --allow-all
```

### 本机（发起查看的一端）
```cmd
:: 局域网
LANClient.exe --host 目标机IP --token 令牌 info

:: 公网（多了 --agent，其余命令不变）
LANClient.exe --host relay.example.com --port 8800 --agent <注册名> --token 令牌 info
```
图形界面 `agent-cs\LANGui.exe`（仅局域网）。

## v2.1 新增能力

| 能力 | 命令 |
|---|---|
| 大文件分块传输（断点续传 + SHA1） | `get` / `put` / `hash` |
| 长任务不占连接（边跑边看） | `job` / `jobout` / `jobs` / `kill` |
| 剪贴板 / 窗口 / 鼠标键盘 | `clip` / `win` / `focus` / `mouse` / `type` / `paste` |
| 目录树与网卡 | `ls --depth 2 --du --filter` / `net` |

## 目录

```
agent-cs\       C# 版（推荐）：源码 + 3 个 exe + 编译脚本
relay-server\   公网中转服务端（已部署于阿里云 relay.example.com:8800，
                systemd 服务名 lanrelay，随开机自启）
python\         Python 版（基础 9 接口兼容，PyInstaller 打包 25MB，备用）
docs\           文档
```

## 关键信息

| 项 | 值 |
|---|---|
| 中转服务器 | relay.example.com:8800（阿里云，安全组已放行） |
| Relay 密钥 | <你的共享密钥> |
| 服务器运维 | `ssh inst1` → `systemctl status lanrelay` |
| 实测延迟 | 局域网 <5ms，公网直连 ~76ms |
| 在线列表 | `curl "http://relay.example.com:8800/a/x?key=<密钥>"`（v2.1 起必须带 key） |
