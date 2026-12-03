# LAN Agent C# 版

局域网远程查看/调试工具。**单文件 exe、零依赖、无需管理员权限、删文件夹即彻底清除。**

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
  LAN Agent 2.0  —— 局域网调试代理 (C#)
==============================================================
  主机名   : J504-18
  内网 IP  : 192.168.1.101
  监听     : 0.0.0.0:8765
  令牌     : tu9wEbweRRZp_zCS_daGx-OUSrf3_CAx
  命令执行 : 已开启（白名单）
  文件写入 : 关闭
  审计日志 : C:\Users\J504\Downloads\agent_audit.log
--------------------------------------------------------------
```

**记下 IP 和令牌。**

### 你的机器：命令行

```cmd
LANClient.exe --host 192.168.1.101 --token tu9wEbwe... info
```

### 你的机器：图形界面

双击 `LANGui.exe` → 填 IP / 端口 / 令牌 → 点「连接」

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

**省掉 --token**：把令牌写进 `client_token.txt`（和 exe 同目录），或设环境变量 `LAN_AGENT_TOKEN`。

---

## 服务端启动选项

```cmd
LANAgent.exe                          :: 只读模式（默认，最安全）
LANAgent.exe --allow-exec             :: + 执行命令（白名单内）
LANAgent.exe --allow-write            :: + 写文件
LANAgent.exe --allow-all              :: 两者都开
LANAgent.exe --port 8790              :: 换端口
LANAgent.exe --exec-whitelist go,cargo :: 追加白名单程序
LANAgent.exe --new-token              :: 重新生成令牌
LANAgent.exe --help                   :: 完整帮助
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
| **令牌鉴权** | 所有请求校验 `X-Auth-Token`，常量时间比较防时序攻击 |
| **默认只读** | 不加参数启动**完全不能执行命令** |
| **命令白名单** | 22 个程序，`argv[0]` 精确匹配；`del`/`format` 被拒 |
| **写入备份** | 覆盖已有文件前自动备份为 `.bak_yyyyMMdd_HHmmss` |
| **审计日志** | 每次操作记录 时间/IP/成败/动作/参数 |
| **仅监听局域网** | 不做外网穿透（tunnel 模式本期未实现） |

**使用边界**：只在自有或获授权的机器上运行，只在可信网络使用。不用时关闭窗口，删除文件夹即彻底清除。

---

## 与 Python 版的差异

完全兼容，但有几点改进：

| 项 | Python 版 | C# 版 |
|---|---|---|
| `agent_dir` 尾部 | 无斜杠 | 有斜杠（`Path.GetFullPath` 特性） |
| `python` 字段 | `3.12.0` | `N/A (C#)` |
| `os` 字段格式 | `Windows 11 10.0.26100` | `Win32NT 6.2.9200.0` |
| `processor` | `AMD64 Family 25...` | `AMD Ryzen 5 5600G...`（注册表读） |
| `client_token.txt` | PyInstaller 临时目录（bug） | **exe 同目录**（已修） |
| `grep --case` | 无效（`"False"` 为真值） | 有效 |
| `Write` 备份 | `copy2` | `File.Copy` |

**接口、JSON 结构、字段名、编码标签全部一致**，客户端可互换。

---

## 重新编译

改完 `.cs` 后双击 `build.bat`：

```cmd
build.bat
```

会生成三个 exe。只需 .NET Framework 4.0 编译器（Windows 自带），**不需要装 Visual Studio**。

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
令牌不对。看客户机的 `agent_token.txt`，或 `启动代理.bat` 选 [5] 重新生成。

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
├── Common.cs         共用层（JSON/HTTP/编码探测）
├── Agent.cs          服务端
├── Client.cs         命令行客户端
├── Gui.cs            WinForms 界面
├── GuiMain.cs        GUI 入口
├── build.bat         一键编译
├── 启动代理.bat      服务端启动菜单
├── LANAgent.exe      服务端（生成）
├── LANClient.exe     命令行客户端（生成）
└── LANGui.exe        图形界面（生成）

运行时自动生成（同 exe 目录）：
  agent_token.txt     访问令牌（服务端）
  agent_audit.log     审计日志（服务端）
  client_token.txt    可选（客户端自动读令牌）
  gui_last.txt        可选（GUI 记住上次输入）
  shots\              截图目录（GUI）
```

**删除整个文件夹 = 彻底清除，不留任何痕迹。**
