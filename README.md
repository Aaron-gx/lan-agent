# LAN Agent —— 局域网/公网远程调试代理

**局域网 / 公网远程查看与调试工具** —— 单文件 exe、零依赖、免安装、双击即用、删文件夹即彻底清除。

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%207%2B-blue)
![Size](https://img.shields.io/badge/agent%20size-~85KB-success)

## 为什么开发这个

这个工具诞生于一个真实痛点：**用 AI 助手（Claude Code / Cursor 等）调试另一台电脑上的嵌入式项目时，AI 看不到那台机器**。

典型场景：目标机的 Keil / IAR 工程编译报错，AI 只能靠人工截图或手抄报错文本——信息支离破碎、来回传话效率极低；想让它跑个命令验证，又要一步步口头指导。多台机器挨个远程桌面，连接不稳定还得记密码。

LAN Agent 解决的方式很简单：**在目标电脑上双击一个 exe，AI 立刻获得那台机器的"眼睛和手"**——

- 直接读编译输出原文（`tail build.log`），不用截图
- 直接看工程目录结构和源码（`grep` 全局搜索）
- 直接跑命令验证（`sh python --version`）、截图看屏幕
- 跨网段也能用（把 exe 拷到任何能上网的机器，AI 通过公网中转继续调试）

**用完即走**：不装服务、不写注册表，调试完删除 exe 文件夹就无任何痕迹——这在"不能在客户/学校电脑上留东西"的场景里是硬需求。

## 解决什么问题

| 传统方式的痛 | LAN Agent 的解法 |
|---|---|
| 截图/手抄报错给 AI，信息失真 | AI 直接 `tail` / `read` 原始日志与源码（GBK 自动识别） |
| 远程桌面笨重、要记密码、连不稳 | 85KB exe 双击即用，令牌鉴权，公网 76ms 延迟 |
| 帮忙装环境要一步步电话指导 | AI 直接 `sh` 执行命令，看真实返回码 |
| 工具装上去残留痕迹，客户电脑不让留 | 不写注册表不装服务，删文件夹即彻底清除 |
| 目标机在 NAT 后，外网连不进去 | Agent 主动连出（反向隧道），无需开端口 |
| ToDesk 等商业远控全家桶太重 | 单文件零依赖，功能够用且可审计 |

## 这是什么

一个极简的远程运维 Agent：在目标电脑上双击运行，你就能从另一台机器（局域网或公网）查看它的环境、读文件、搜代码、看进程、截图、执行白名单命令。

## 特性

- **单文件、零依赖** —— 目标机只需一个 85KB 的 exe（.NET Framework 4.0，Win7+ 自带），不装服务、不写注册表，删文件夹即彻底清除
- **双模式** —— 局域网直连（`--mode lan`，默认）/ 公网反向隧道（`--mode tunnel`，穿透 NAT）
- **协议极简** —— 隧道模式为纯 HTTP 字节透传，天然兼容各种代理/隧道环境
- **默认安全** —— 令牌鉴权 + 命令白名单 + 全量审计日志；不加开关时**完全只读**
- **编码自愈** —— UTF-8 / GB18030 自动探测，中文源码/日志不乱码
- **带 GUI** —— 可选的图形客户端（目录浏览/文件预览/搜索/截图/执行）
- **v2.1：能搬大文件、能跑长任务、能操作桌面** —— 分块传输（断点续传 + SHA1）、异步作业（不受 120s 限制）、剪贴板/窗口/鼠标键盘

## 快速开始

### 编译（只需 Windows 自带编译器，无需装 VS）

```cmd
cd agent-cs
build.bat
```

产出 `LANAgent.exe`（~85KB）、`LANClient.exe`、`LANGui.exe`，完整编译日志写入 `build_log.txt`。
`build.bat` 已指定 `/codepage:65001`，源文件无 BOM 也不会把中文编成乱码。

### 局域网模式

**目标机**：
```cmd
LANAgent.exe --allow-exec
```

**你的机器**：
```cmd
LANClient.exe --host 192.168.1.101 --token <目标机窗口显示的令牌> info
LANClient.exe --host 192.168.1.101 --token xxx tail "D:\build.log" -n 60
```

### 公网模式（穿透 NAT，跨网段）

1. 在一台有公网 IP 的服务器上启动中转：
   ```bash
   python3 relay-server/relay/relay.py --port 8800 --key <随机生成一个长密钥>
   ```
2. 目标机（任何能上网的地方）：
   ```cmd
   LANAgent.exe --mode tunnel --relay <服务器IP>:8800 --relay-key <同一个密钥> --allow-exec
   ```
3. 你（任何地方）——加 `--agent <注册名>`，其余命令与局域网完全一致：
   ```cmd
   LANClient.exe --host <服务器IP> --port 8800 --agent <目标机注册名> --token <令牌> info
   ```
   也可以直接用 curl：
   ```cmd
   curl "http://<服务器IP>:8800/a/<目标机注册名>/info?token=<目标机令牌>"
   ```

**实测性能**：跨公网端到端延迟 ~76ms（中位），10 并发无失败。

## 支持的操作

### 基础（v2.0）

| 操作 | 说明 | 需要开关 |
|---|---|---|
| `info` | 主机名/系统/磁盘/Python/网卡 | 只读 |
| `ls` | 列目录（支持 `depth` / `filter` / `du`） | 只读 |
| `read` | 读文件（offset/limit 分段） | 只读 |
| `grep` | 递归正则搜索（可按扩展名过滤） | 只读 |
| `head` / `tail` | 看文件头/尾 N 行（排查编译报错神器） | 只读 |
| `processes` | 进程列表（可过滤） | 只读 |
| `screenshot` | 截图（可只截某个窗口，传 `hwnd`） | 只读 |
| `exec` | 执行命令（22 个白名单程序） | `--allow-exec` |
| `write` | 写文件（覆盖前自动备份） | `--allow-write` |

### v2.1 新增

| 操作 | 说明 | 需要开关 |
|---|---|---|
| `download` / `upload` | 裸字节分块传输，断点续传，单块 16MB | 只读 / `--allow-write` |
| `hash` | SHA1 / MD5 / SHA256（流式，不占内存） | 只读 |
| `mkdir` | 创建目录 | `--allow-write` |
| `net` | 网卡枚举，标注 Clash TUN 等虚拟网卡 | 只读 |
| `job` / `jobs` / `job_kill` | 异步作业，输出按字节偏移增量读取 | `--allow-exec` |
| `clipboard` | 读 / 写远端剪贴板 | `--allow-control` |
| `windows` / `focus` | 窗口列表 / 切前台 | `--allow-control` |
| `input` / `paste` | 鼠标键盘 / 中文粘贴（剪贴板 + Ctrl+V） | `--allow-control` |

对应的客户端子命令：`get put hash mkdir net job jobout jobs kill clip win focus mouse type paste`。

逐条改动原因（十个实战问题的复盘）见 [docs/升级说明-v2.1.md](docs/升级说明-v2.1.md)。

## 安全设计

| 层 | 机制 |
|---|---|
| 鉴权 | 每台目标机独立令牌，常量时间比较；优先 `Authorization: Bearer`，其次 `X-Auth-Token`，最后才 `?token=` |
| 令牌形式 | Crockford Base32（去掉 `I L O U 0 1`），24 位 ≈ 120 bit 熵，不会抄错 |
| 令牌落盘 | DPAPI 加密（绑定当前 Windows 用户），不可用时自动降级并提示 |
| 爆破防护 | 令牌错误次数累计、递增延迟（200ms×n，封顶 2s）、第 3 次控制台告警 |
| 命令 | 白名单精确匹配（python/git/cmd 等 22 个），`del`/`format` 被拒 |
| 权限分级 | 只读 / `--allow-exec` / `--allow-write` / `--allow-control`，`--allow-all` 才全开 |
| 审计 | 所有操作记录 时间/IP/动作/参数 到 `agent_audit.log` |
| 写入 | 覆盖前自动备份 `.bak_yyyyMMdd_HHMMSS` |
| 网络 | 默认只监听局域网；隧道模式下目标机是**主动连出**，不需要在目标机开端口 |
| 中转 | 在线列表 `/a/x` 必须带共享密钥；空闲 Agent 由探活线程自动回收 |

> ⚠️ 本工具仅供**自有或获授权设备**的运维调试使用，请勿用于未授权访问。

## 目录结构

```
agent-cs\       C# 版服务端+客户端+GUI（推荐，单文件零依赖）
relay-server\   公网中转服务（Python 3，单文件；含 18 项自测）
python\         Python 版 Agent（基础 9 接口协议兼容，可互换使用）
docs\           完整使用手册、Python 版说明、v2.1 升级说明
docs\poc\       技术验证源码（TcpListener 免管理员权限、C# 截图等）
```

## 设计取舍

- **为什么 C# 而不是 Go/Rust**：目标机只需 .NET 4.0（Win7+ 自带），编译用 Windows 自带 csc，零工具链依赖
- **为什么手写 HTTP 而不用 HttpListener**：`HttpListener` 的 URL ACL 需要管理员权限，违背"双击即用"；`TcpListener` 实测普通用户即可
- **为什么隧道用裸 HTTP 透传**：长度帧协议会被某些代理/TLS 隧道重排字节；HTTP 语义天然免疫
- **为什么不用 PyInstaller**：自解压包体积大（25MB vs 85KB）、启动慢、国内杀软误报率高
- **为什么大文件不走文本接口**：`/read` 有 2MB 上限且强制编码探测，二进制必坏；单开 `/download` 走裸字节才能断点续传

## 许可证

[MIT](LICENSE)
