# LAN Agent C# 版 v2.1

局域网/公网远程查看与调试工具。**单文件 exe、零依赖、无需管理员权限、删文件夹即彻底清除。**

> v2.1 改了什么、为什么改，见 [../docs/升级说明-v2.1.md](../docs/升级说明-v2.1.md)。

## 为什么用 C# 版

| 对比 | Python 版（PyInstaller） | **C# 版** |
|---|---|---|
| 服务端体积 | 25.7 MB | **44.5 KB**（小 590 倍） |
| 客户端体积 | 7.5 MB | **27.6 KB** |
| 启动速度 | 1-3 秒（解压） | **瞬间** |
| 杀软误报 | 高（自解压包是重灾区） | **极低**（Defender 实测 CLEAN） |
| 管理员权限 | 需要 | **不需要**（TcpListener 实测验证） |
| 依赖 | 无（已打包） | .NET Framework 4.0（Win7+ 自带） |
| 删除残留 | 需清理 | **删文件夹即净**（不写注册表/服务） |

**协议 100% 兼容** —— Python 客户端能连 C# 服务端，C# 客户端也能连 Python 服务端。

---

## 三个程序

| 文件 | 大小 | 用途 | 放哪 |
|---|---|---|---|
| **LANAgent.exe** | 44.5 KB | 服务端 | **客户机** |
| **LANClient.exe** | 27.6 KB | 命令行客户端 | 你的机器 |
| **LANGui.exe** | 30.2 KB | 图形界面 | 你的机器 |
| `启动代理.bat` | — | 服务端启动菜单 | 和 LANAgent 一起 |

---

## 快速开始

### 客户机：双击 `启动代理.bat`

选 **[2] 只读 + 执行命令**，窗口会显示：

```
==============================================================
  LAN Agent 2.1  —— 局域网调试代理 (C#)
==============================================================
  主机名   : J504-18
  内网 IP  : 10.71.133.118
  监听     : 0.0.0.0:8765
  令牌     : KX7M2QW9RTVHBNJ4YFSG3CDP
  命令执行 : 已开启（白名单）
  文件写入 : 关闭
  剪贴板键鼠 : 关闭
  审计日志 : C:\Users\J504\Downloads\agent_audit.log
--------------------------------------------------------------
```

**记下 IP 和令牌**（v2.1 起是 Crockford Base32，不含 `I L O U 0 1`，不会再抄错）。

### 你的机器：命令行

```cmd
LANClient.exe --host 10.71.133.118 --token KX7M2QW9RTVHBNJ4YFSG3CDP info
```

### 公网模式（目标机在 NAT 后 / 跨网段）

目标机主动连出到中转服务器：

```cmd
LANAgent.exe --mode tunnel --relay relay.example.com:8800 --relay-key <共享密钥> --allow-all
```

你这边加一个 `--agent <注册名>`，其余命令完全不变：

```cmd
LANClient.exe --host relay.example.com --port 8800 --agent j504-18 --token TOKEN info
```

### 你的机器：图形界面

双击 `LANGui.exe` → 填 IP / 端口 / 令牌 → 点「连接」（仅支持局域网直连）

界面有 5 个标签页：
- **浏览文件** —— 双击目录进入，双击文件查看内容
- **文件内容** —— 带编码识别的只读预览（等宽字体）
- **搜索** —— 目录 + 关键词 + 扩展名过滤
- **进程** —— 带过滤的进程列表
- **执行命令** —— 输入命令回车执行，输出在下方

---

## 命令行完整用法

```cmd
:: 机器信息、磁盘
LANClient.exe --host IP --token T info

:: 列目录
LANClient.exe --host IP --token T ls "D:\"

:: 读文件（自动识别 UTF-8 / GBK）
LANClient.exe --host IP --token T read "D:\a.c" --limit 100
LANClient.exe --host IP --token T read "D:\a.c" --offset 500 --limit 50

:: 搜索（支持扩展名过滤）
LANClient.exe --host IP --token T grep "D:\ZStack" "Network Formation" --ext c,h

:: 看日志头/尾
LANClient.exe --host IP --token T tail "D:\build.log" -n 60
LANClient.exe --host IP --token T head "D:\a.c" -n 20

:: 进程（带过滤）
LANClient.exe --host IP --token T ps iar

:: 截图
LANClient.exe --host IP --token T shot screen.png
LANClient.exe --host IP --token T shot big.png --width 2560

:: 执行命令（客户机需开 --allow-exec）
LANClient.exe --host IP --token T sh python --version
LANClient.exe --host IP --token T sh git status --cwd "D:\proj"
```

### v2.1 新增命令

```cmd
:: 大文件分块传输（4MB 一片，带进度条和 SHA1 校验，断点续传）
LANClient.exe --host IP --token T get "D:\big\a.iso" a.iso --resume
LANClient.exe --host IP --token T put a.iso "D:\big\a.iso" --resume
LANClient.exe --host IP --token T hash "D:\big\a.iso" --algo sha256

:: 长任务不占连接（不受 120s 限制，边跑边看）
LANClient.exe --host IP --token T job "tar -cf D:\a.tar -C D:\ proj"
LANClient.exe --host IP --token T jobout <id>
LANClient.exe --host IP --token T jobs
LANClient.exe --host IP --token T kill <id>

:: 目录与网络
LANClient.exe --host IP --token T ls "D:\" --depth 2 --du --filter "*.cs;*.h"
LANClient.exe --host IP --token T mkdir "D:\new"
LANClient.exe --host IP --token T net          :: 网卡列表，虚拟卡会被标出来

:: 剪贴板 / 窗口 / 键鼠（客户机需开 --allow-control）
LANClient.exe --host IP --token T clip                  :: 读
LANClient.exe --host IP --token T clip "要写进去的文字"   :: 写
LANClient.exe --host IP --token T win chrome            :: 窗口列表
LANClient.exe --host IP --token T focus chrome          :: 切前台
LANClient.exe --host IP --token T mouse 800 600 --click
LANClient.exe --host IP --token T type "mkdir test"     :: 仅 ASCII
LANClient.exe --host IP --token T paste "D:\中文目录"     :: 中文走剪贴板
```

**省掉 --token**：把令牌写进 `client_token.txt`（和 exe 同目录），或设环境变量 `LAN_AGENT_TOKEN`。
**公网模式**：加 `--host <relay IP> --port 8800 --agent <注册名>`，子命令不变。

---

## 服务端启动选项

```cmd
LANAgent.exe                          :: 只读模式（默认，最安全）
LANAgent.exe --allow-exec             :: + 执行命令（白名单内）
LANAgent.exe --allow-write            :: + 写文件
LANAgent.exe --allow-control          :: + 剪贴板/窗口/鼠标键盘
LANAgent.exe --allow-all              :: 三者全开
LANAgent.exe --port 8790              :: 换端口
LANAgent.exe --exec-whitelist go,cargo :: 追加白名单程序
LANAgent.exe --token KX7M2QW9...      :: 指定令牌（默认随机生成）
LANAgent.exe --new-token              :: 重新生成令牌
LANAgent.exe --help                   :: 完整帮助

:: 公网模式
LANAgent.exe --mode tunnel --relay relay.example.com:8800 --relay-key <密钥> ^
             --name j504-18 --allow-all
```

### 防火墙（只需一次）

首次要在**其他机器**访问，需放行端口。管理员身份运行一次：

```cmd
LANAgent.exe --open-firewall
```

之后双击启动即可，**不再需要管理员权限**。

清理规则：
```cmd
LANAgent.exe --delete-firewall
```

---

## 安全设计

| 措施 | 说明 |
|---|---|
| **令牌鉴权** | 所有请求校验令牌，常量时间比较防时序攻击；优先 `Authorization: Bearer`，其次 `X-Auth-Token`，最后才 `?token=`（会进代理日志） |
| **令牌不可混淆** | Crockford Base32（去掉 `I L O U 0 1`），24 位 ≈ 120 bit 熵 |
| **令牌加密落盘** | DPAPI（当前用户密钥）；拷到别的机器解不开时给中文提示并降级明文 |
| **默认只读** | 不加参数启动**完全不能执行命令** |
| **权限分级** | 只读 / +exec / +write / +control，`--allow-all` 才全开 |
| **命令白名单** | 22 个程序，`argv[0]` 精确匹配；`del`/`format` 被拒 |
| **写入备份** | 覆盖已有文件前自动备份为 `.bak_yyyyMMdd_HHmmss` |
| **爆破可见** | 令牌错误次数累计、递增延迟、第 3 次控制台告警；`/info` 暴露 `security` 字段 |
| **审计日志** | 每次操作记录 时间/IP/成败/动作/参数 |
| **公网列表要密钥** | relay 的 `/a/x` 必须带 `?key=`，否则只能看到在线数量 |

**使用边界**：只在自有或获授权的机器上运行，只在可信网络使用。不用时关闭窗口，删除文件夹即彻底清除。
公网模式仍是明文 HTTP，需要保密请前置 TLS。

---

## 与 Python 版的差异

**基础 9 个接口完全兼容**（info/ls/read/grep/head_tail/processes/screenshot/exec/write），客户端可互换。
v2.1 新加的 14 个接口 Python 版**没有实现**，用 Python 服务端时这些命令会返回 `未知操作`。

基础接口上的细节差异：

| 项 | Python 版 | C# 版 |
|---|---|---|
| `agent_dir` 尾部 | 无斜杠 | 有斜杠（`Path.GetFullPath` 特性） |
| `python` 字段 | `3.12.0` | `N/A (C#)` |
| `os` 字段格式 | `Windows 11 10.0.26100` | `Win32NT 6.2.9200.0` |
| `processor` | `AMD64 Family 25...` | `AMD Ryzen 5 5600G...`（注册表读） |
| `client_token.txt` | PyInstaller 临时目录（bug） | **exe 同目录**（已修） |
| `grep --case` | 无效（`"False"` 为真值） | 有效 |
| `Write` 备份 | `copy2` | `File.Copy` |
| 令牌字符集 | UUID 风格（含 `l/I/0/O`） | Crockford Base32 |
| 令牌落盘 | 明文 | DPAPI 加密 |

---

## 重新编译

改完 `.cs` 后双击 `build.bat`：

```cmd
build.bat
```

会生成三个 exe。只需 .NET Framework 4.0 编译器（Windows 自带），**不需要装 Visual Studio**。

编译顺序（`build.bat` 里已写好）：

```
LANAgent.exe  ← Common.cs + Extra.cs + Agent.cs + Tunnel.cs
LANClient.exe ← Common.cs + Extra.cs + Client.cs  (/r:System.Windows.Forms.dll)
LANGui.exe    ← Common.cs + Gui.cs + GuiMain.cs
```

`Extra.cs` 是新文件（v2.1），装着令牌、哈希、剪贴板、窗口、作业、网卡这些底层原语，
这样 `Agent.cs` 的改动可以保持最小。

---

## 常见问题

**Q: 另一台机器连不上？**
1. 确认同一网段（IP 前三段相同）
2. 客户机防火墙放行（管理员执行一次）：
   ```cmd
   LANAgent.exe --open-firewall
   ```
3. 客户机自测：`LANClient.exe --host 127.0.0.1 --token T info`

**Q: 提示 unauthorized？**
令牌不对。看客户机窗口打印的令牌，或 `启动代理.bat` 选 [5] 重新生成。
v2.1 起 `agent_token.txt` 是 DPAPI 加密的（拷到别的机器解不开），**要看令牌就看窗口或重新生成**。

**Q: 公网模式一直重连？**
先看 relay 日志。v2.1 的 Agent 在注册成功后失败会 1s 重试，如果日志里持续「上线/下线」交替，
多半是 `--relay-key` 不匹配（relay 会回 `{"ok":false,"error":"invalid key"}`，Agent 会打印「注册被拒」）。

**Q: 拉大文件很慢 / 中断了？**
用 `get --resume`，断了重跑会从已有字节处继续。单块 4MB，十六进制约 120 个请求/GB。

**Q: 中文粘不进去？**
`type` 走的是 `keybd_event`，只能 ASCII。中文用 `paste`——它会写远端剪贴板再发 Ctrl+V。

**Q: 窗口一闪就没了？**
说明启动失败。用命令行运行看错误：
```cmd
LANAgent.exe --port 8765
```
常见原因：端口被占用、需要更高权限。

**Q: 杀软拦截？**
Defender 实测三个 exe 全部 CLEAN。若其他杀软误报，加白名单即可；源码在 `.cs` 文件可自行审查。

**Q: 中文乱码？**
exe 内部统一 UTF-8。若在 Git Bash 下 `curl` 输出乱码，是终端编码问题，用 `LANClient.exe` 或 GUI 查看正常。

---

## 文件清单

```
csharp\
├── Common.cs         共用层（JSON/HTTP/编码探测/分块收发）
├── Extra.cs          底层原语（令牌/DPAPI/哈希/剪贴板/窗口/作业/网卡）
├── Agent.cs          服务端
├── Tunnel.cs         公网隧道客户端
├── Client.cs         命令行客户端
├── Gui.cs            WinForms 界面
├── GuiMain.cs        GUI 入口
├── build.bat         一键编译
├── 启动代理.bat      服务端启动菜单
├── LANAgent.exe      服务端（生成）
├── LANClient.exe     命令行客户端（生成）
└── LANGui.exe        图形界面（生成）

运行时自动生成（同 exe 目录）：
  agent_token.txt     访问令牌（服务端，DPAPI 加密）
  agent_audit.log     审计日志（服务端）
  jobs\               异步作业的输出文件（服务端）
  client_token.txt    可选（客户端自动读令牌）
  gui_last.txt        可选（GUI 记住上次输入）
  shots\              截图目录（GUI）
```

**删除整个文件夹 = 彻底清除，不留任何痕迹。**
