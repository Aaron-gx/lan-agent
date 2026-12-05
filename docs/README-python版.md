# LAN Agent —— 局域网远程环境查看工具

给「另一台机器」开一个带令牌校验的 HTTP 接口，我（或你）用命令行就能查环境、看文件、搜代码、截图，不用来回截图复制。

## 快速开始

### 第 1 步：在被调试的机器上启动代理

把 `_lan_agent` 整个文件夹拷过去，双击 **`启动代理.bat`**，选 **[1] 只读模式**。

窗口会打印类似：

```
  主机名   : J504-PC
  内网 IP  : 10.7.80.55
  监听     : 0.0.0.0:8765
  令牌     : 1cBOztlnwIZoIneMAg7uHfvhpFntLS2O
```

**记下 内网 IP 和 令牌。**

> 首次运行会自动生成 `agent_token.txt`，之后复用同一个令牌。

### 第 2 步：在另一台机器上查询

```bash
# 先测通
python client.py --host 10.7.80.55 --token 1cBOztl... info

# 看目录
python client.py --host 10.7.80.55 --token xxx ls "D:\\ZStack"

# 看文件（GBK 中文自动识别）
python client.py --host 10.7.80.55 --token xxx read "D:\\ZStack\\a.c" --offset 100 --limit 50

# 搜索代码
python client.py --host 10.7.80.55 --token xxx grep "D:\\ZStack" "Network Formation" --ext c

# 看日志尾部（排查编译错误神器）
python client.py --host 10.7.80.55 --token xxx tail "D:\\build.log" -n 60

# 看进程（比如 IAR 有没有卡住）
python client.py --host 10.7.80.55 --token xxx ps iar

# 截图看屏幕
python client.py --host 10.7.80.55 --token xxx shot screen.png

# 执行命令（目标端需启动时选 [2]）
python client.py --host 10.7.80.55 --token xxx sh python --version
```

## 用环境变量省掉 --token

```bash
set LAN_AGENT_TOKEN=1cBOztl...
python client.py --host 10.7.80.55 info
```

或把令牌写进 `client_token.txt`（与 client.py 同目录）。

## 接口一览

| 接口 | 说明 |
|---|---|
| `GET /info` | 主机名、系统、Python、IP、磁盘 |
| `GET /ls?path=` | 列目录 |
| `GET /read?path=&offset=&limit=` | 读文件（自动识别 UTF-8/GBK） |
| `GET /grep?path=&pattern=&ext=` | 递归搜文本（正则） |
| `GET /head_tail?path=&n=&which=` | 看文件头/尾 N 行 |
| `GET /processes?filter=` | 进程列表 |
| `GET /screenshot?max_width=` | 截屏返回 PNG |
| `POST /exec` | 执行命令（需 --allow-exec + 白名单） |

浏览器里也能直接看（方便临时用）：
`http://10.7.80.55:8765/info?token=你的令牌`

## 安全设计

| 措施 | 说明 |
|---|---|
| 令牌鉴权 | 所有请求必须带 `X-Auth-Token`，不匹配直接 401 |
| 默认只读 | 不启动开关时**不能执行任何命令** |
| 命令白名单 | 开了执行也只允许 python/git/cmd 等固定程序，`del`、`format` 这类会被拒 |
| 审计日志 | 每次操作（谁、什么时候、做了什么、成功失败）追加到 `agent_audit.log` |
| 局域网内 | 工具本身不做外网穿透，只在你的网段可达 |

**务必注意**：只在你自己的机器、或你管理且获授权的实验机上运行；只在可信内网使用；不要把端口映射到公网；不用时关掉窗口（关窗口即停止服务）。

## 常见问题

**Q: 另一台机器连不上？**
1. 确认两台在同一网段（IP 前三段相同，如都是 `10.7.80.x`）
2. 目标机器防火墙放行端口：
   ```cmd
   netsh advfirewall firewall add rule name="LAN Agent" dir=in action=allow protocol=TCP localport=8765
   ```
3. 在目标机器本机先测：`python client.py --host 127.0.0.1 --token xxx info`

**Q: 提示 unauthorized？**
令牌不对。用 `启动代理.bat` 选 [4] 重新生成，或直接看 `agent_token.txt`。

**Q: 截图报"未安装 Pillow"？**
```bash
pip install pillow
```
不装也不影响其他功能。

**Q: 中文乱码？**
新版已自动处理（UTF-8/GBK 双探测 + 客户端输出转 UTF-8）。若仍乱码，检查终端编码，或输出到文件再用编辑器打开：
```bash
python client.py ... read "..." > out.txt
```

## 文件说明

| 文件 | 用途 |
|---|---|
| `agent.py` | 服务端（在被调试机器上运行） |
| `client.py` | 客户端（在你自己的机器上运行） |
| `启动代理.bat` | Windows 一键启动菜单 |
| `agent_token.txt` | 自动生成的访问令牌（**别外传**） |
| `agent_audit.log` | 操作审计日志 |
| `client_token.txt` | 可选，客户端自动读取令牌 |
