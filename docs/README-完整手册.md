# LAN Agent —— 完整使用手册（局域网 + 公网）v2.1

远程查看/调试工具。三个单文件 exe，**零依赖、免安装、双击即用、删文件夹即彻底清除**。

> v2.1 有哪些新东西、为什么改，见 [升级说明-v2.1.md](升级说明-v2.1.md)。

## 架构总览

```
【局域网模式 lan】
  你 ──HTTP──> 客户机 LANAgent（监听 8765）

【公网模式 tunnel】
  客户机 LANAgent ──主动连出──> 阿里云 Relay:8800 <──你── 
                                  (relay.example.com)
```

| 模式 | 适用场景 | 延迟 |
|---|---|---|
| `lan` | 同网段（实验室） | <5ms |
| `tunnel` | 跨网段/公网/客户机在 NAT 后 | **50-100ms** |

---

## 一、快速开始

### 场景 A：局域网（你在实验室，目标机就在旁边）

**目标机**：拷 `LANAgent.exe` 过去，双击（或命令行加参数）。

**你的机器**：
```cmd
LANClient.exe --host 目标机IP --token 令牌 info
```

### 场景 B：公网/跨网段（目标机在别的科室/家/客户处）

**服务器**：已部署好 `lanrelay.service`（8800 端口，开机自启），无需再动。

**目标机**：拷 `LANAgent.exe`，运行：
```cmd
LANAgent.exe --mode tunnel --relay relay.example.com:8800 --relay-key <你的共享密钥> --allow-all
```
（可选 `--name 客户机名字`，默认用机器名）

**你的机器**：加一个 `--agent <注册名>` 即可，其余命令和局域网完全一样：

```cmd
LANClient.exe --host relay.example.com --port 8800 --agent 客户机名字 --token 令牌 info
LANClient.exe --host relay.example.com --port 8800 --agent 客户机名字 --token 令牌 ls "D:\"
```

（v2.1 之前只能手写 curl，见下方「公网命令对照」，仍然可用。）

---

## 二、公网命令对照表

局域网：`LANClient.exe --host 目标IP --token 令牌 <命令>`
公网：`LANClient.exe --host RelayIP --port 8800 --agent <注册名> --token 令牌 <命令>`

原理：`--agent` 会把请求路径前缀成 `/a/<注册名>`，所有子命令零改动共用同一套代码。
手写 curl 也可以：

```cmd
:: 假设目标机注册名是 "j504-18"，你的令牌是 TOKEN

:: 机器信息
curl "http://relay.example.com:8800/a/j504-18/info?token=%TOKEN%"

:: 列目录
curl "http://relay.example.com:8800/a/j504-18/ls?token=%TOKEN%&path=D:\"

:: 读文件
curl "http://relay.example.com:8800/a/j504-18/read?token=%TOKEN%&path=D:\a.c&offset=100&limit=50"

:: 搜索
curl "http://relay.example.com:8800/a/j504-18/grep?token=%TOKEN%&path=D:\&pattern=xxx&ext=c,h"

:: 进程
curl "http://relay.example.com:8800/a/j504-18/processes?token=%TOKEN%&filter=iar"

:: 截图（返回 PNG，重定向保存）
curl -o shot.png "http://relay.example.com:8800/a/j504-18/screenshot?token=%TOKEN%"

:: 执行命令（POST）
curl -X POST "http://relay.example.com:8800/a/j504-18/exec" ^
  -H "X-Auth-Token: %TOKEN%" -H "Content-Type: application/json" ^
  -d "{\"argv\":[\"python\",\"--version\"]}"

:: 分块下载（第 0 片，8MB）
curl -o part0.bin "http://relay.example.com:8800/a/j504-18/download?token=%TOKEN%&path=D:\a.iso&offset=0&len=8388608"

:: 查看当前在线的 Agent（v2.1 起必须带 key）
curl "http://relay.example.com:8800/a/x?key=%RELAY_KEY%"

:: 运行统计 / 踢下线（v2.1 新增）
curl "http://relay.example.com:8800/a/_admin/stats?key=%RELAY_KEY%"
curl "http://relay.example.com:8800/a/_admin/kick?key=%RELAY_KEY%&name=j504-18"
```

**GUI 用户**：`LANGui.exe` 目前只支持局域网直连。

---

## 三、服务端（LANAgent.exe）启动参数

```cmd
LANAgent.exe                        :: 局域网只读（默认）
LANAgent.exe --allow-exec           :: + 命令执行（白名单）
LANAgent.exe --allow-write          :: + 写文件
LANAgent.exe --allow-control        :: + 剪贴板/窗口/鼠标键盘（v2.1 新增）
LANAgent.exe --allow-all            :: 全开（exec + write + control）
LANAgent.exe --port 8765            :: 局域网监听端口
LANAgent.exe --token KX7M2QW9...    :: 指定令牌（默认随机生成，Crockford Base32）

:: 公网模式
LANAgent.exe --mode tunnel --relay relay.example.com:8800 --relay-key <你的共享密钥>
  --name <注册名>                   :: 可选，默认机器名
  --allow-exec / --allow-write / --allow-control / --allow-all
                                    :: 权限开关同样生效

:: 一次性操作
LANAgent.exe --open-firewall        :: 管理员运行，开 8765 防火墙（局域网模式用）
LANAgent.exe --new-token            :: 重新生成令牌
LANAgent.exe --help                 :: 帮助
```

### 权限矩阵

| 启动参数 | 读文件 | 执行命令 | 写文件 | 剪贴板/键鼠 |
|---|---|---|---|---|
| （无） | ✓ | ✗ | ✗ | ✗ |
| `--allow-exec` | ✓ | ✓ | ✗ | ✗ |
| `--allow-write` | ✓ | ✗ | ✓ | ✗ |
| `--allow-control` | ✓ | ✗ | ✗ | ✓ |
| `--allow-all` | ✓ | ✓ | ✓ | ✓ |

---

## 四、服务器端（已部署，无需管理）

```bash
# 位置: 阿里云 relay.example.com
# 服务: lanrelay.service（systemd，开机自启）
# 端口: 8800（TCP，安全组已放行）
# 代码: /opt/lanrelay/relay.py
# 日志: /var/log/lanrelay.log

# 常用运维命令（SSH: ssh inst1）
systemctl status lanrelay       # 状态
systemctl restart lanrelay      # 重启（会断开所有 Agent 连接）
tail -f /var/log/lanrelay.log   # 实时日志
```

**共享密钥**：`<你的共享密钥>`
（Agent 注册时必须携带，Client 访问时还要有自己的令牌——两套凭证独立）

---

## 五、安全模型

| 层 | 机制 |
|---|---|
| Agent 注册 | 共享密钥 `--relay-key`（防陌生机器冒充），不匹配时返回 `invalid key` |
| 在线列表 | `/a/x` 必须带 `?key=`（v2.1），否则只能看到在线数量 |
| 数据访问 | 令牌 `--token`（每台目标机独立，审计日志记录所有操作） |
| 令牌形式 | Crockford Base32，不含 `I L O U 0 1`，24 位 ≈ 120 bit 熵 |
| 令牌落盘 | DPAPI 加密（当前用户），拷到别的机器解不开 |
| 爆破防护 | 错误次数累计 + 递增延迟（200ms×n，封顶 2s）+ 第 3 次控制台告警 |
| 命令执行 | 白名单 22 个程序，`del`/`format` 等被拒 |
| 文件写入 | 需 `--allow-write`，覆盖前自动备份 |
| 键鼠控制 | 需 `--allow-control`，默认关闭 |
| 传输 | 明文 HTTP（内网可接受；公网如需加密请前置 TLS） |
| 撤离 | 删除 exe 同目录文件夹 = 彻底清除 |

---

## 六、实测性能数据（2026-12-03）

| 场景 | 成功率 | 中位延迟 |
|---|---|---|
| 局域网直连 | 20/20 | <5ms |
| 公网直连（阿里云中转） | 25/25 | **76ms** |
| 公网 10 并发 | 10/10 | 383ms 总耗时 |

---

## 七、常见问题

**Q: Agent 显示"注册成功"但 Client 503？**
Agent 断线了，或者已被探活摘除。看目标机窗口是否还开着：
```cmd
curl "http://relay.example.com:8800/a/x?key=密钥"          :: 看在线列表
curl "http://relay.example.com:8800/a/_admin/stats?key=密钥" :: 看每台的空闲秒数/请求数
```

**Q: 关机后名字还挂在列表里？**
v2.1 起不会了。relay 有 reaper 线程，对空闲超过 180s 的 Agent 发 `GET /ping`，
10s 内不回包就摘除。参数可调：`--ping-idle 180 --ping-interval 60 --ping-timeout 10`。

**Q: 令牌错误？**
局域网：看目标机窗口打印的令牌（`agent_token.txt` 现在是 DPAPI 加密的，别直接打开）。
公网：同上，每台机器独立。

**Q: 想换注册名？**
`--name 新名字`，重连自动生效（旧连接被顶替，relay 日志会打「[顶替]」）。

**Q: 服务器重启后 Agent 会自动重连吗？**
会。注册成功过的连接断了 **1 秒**就重试；从未成功过则指数退避（1→2→4…封顶 30s）+ 抖动。

**Q: 两个目标机怎么区分？**
用不同 `--name` 注册，访问时用 `/a/<名字>/...` 路由，客户端侧就是 `--agent <名字>`。

---

## 八、文件清单

```
_lan_agent\
├── agent-cs\             ← C# 版（推荐，v2.1）
│   ├── Common.cs          共用层
│   ├── Extra.cs           底层原语（v2.1 新增）
│   ├── Agent.cs           服务端
│   ├── Tunnel.cs          公网隧道
│   ├── Client.cs          命令行客户端
│   ├── LANAgent.exe       服务端
│   ├── LANClient.exe      命令行客户端（局域网 + 公网）
│   ├── LANGui.exe         图形界面（仅局域网）
│   ├── build.bat          一键编译
│   └── 启动代理.bat        启动菜单
├── relay-server\relay\   ← 公网中转（已部署到阿里云）
│   ├── relay.py           v2.1：鉴权 / 探活 / 大文件
│   ├── test_relay.py      自测 11 项
│   └── test_ping.py       自测 7 项
├── python\               ← Python 版（保留，基础 9 接口兼容）
└── docs\
    ├── README-完整手册.md   本文件
    ├── README-python版.md
    └── 升级说明-v2.1.md     v2.0→v2.1 逐项说明
```
