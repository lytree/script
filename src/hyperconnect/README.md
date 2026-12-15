# 小米互联 HyperConnect · 原生文件传输调用

> 目标：不逆向传输协议，直接调用官方已装好的原生入口，把文件丢给手机/平板。
> **结构与通讯链路的完整整理见 [ARCHITECTURE.md](./ARCHITECTURE.md)**；本文只讲怎么用。

## 0. 结论速览

脚本是 .NET 10 file-based app，**直接用 `dotnet` 跑 `.cs`，不经过 run.ps1、也不需要 PowerShell**：

| 想干什么 | 怎么做 |
|---|---|
| 一条命令发文件 | `dotnet src/hyperconnect/hyperconnect.cs -- send D:\a.pdf D:\b.jpg` |
| 收手机发来的文件 | `dotnet src/hyperconnect/hyperconnect.cs -- recv --auto-accept --move-to D:\inbox` |
| 看安装/进程/配对设备/链路 | `dotnet src/hyperconnect/hyperconnect.cs -- info` |
| 发不出去先体检 | `dotnet src/hyperconnect/hyperconnect.cs -- doctor` |
| 只演练不启动 | `dotnet src/hyperconnect/hyperconnect.cs -- send .\a.pdf --dry-run` |

> 在仓库根目录执行即可；`--` 之后的参数才是脚本自己的。要求 .NET SDK 10+（`dotnet --version` 应 ≥ 10）；
> `recv --auto-accept` 用的是 Windows UI Automation，脚本因此以 `net10.0-windows` + WPF 框架编译（SDK 自带桌面运行时）。

`send` 走应用自带的入口（argv / `hyperconnect://`），唤起**原生发送窗口**并预填文件，**最后一步要在窗口里点设备**。

`recv` 是接收侧：手机发起传输，PC 端必须在应用里点一次「接收」（`--auto-accept` 用 UI Automation 代点），脚本负责报进度、报落盘路径，并可自动移动文件。见 §4.2。

原本设想的「`push` 指定设备、零点击」在本版本不可用：`main.js` 有一段打包态安全门

```js
Pe = ["remote-debugging-port","remote-debugging-pipe","inspect","inspect-brk","inspect-wait"];
app.isPackaged && (Pe.some(s => app.commandLine.hasSwitch(s)) || argv.some(...)) && (app.exit(1))
```

安装版一定 `isPackaged`，所以带调试端口启动会立刻以码 1 退出（控制台打印
`[security] Debugging switches are unavailable in packaged applications.`）。`push` 子命令保留着，
在开发版构建上仍可用；正式版请用 `send`。详见 [ARCHITECTURE.md](./ARCHITECTURE.md) §12.3。

---

## 1. 安装布局（摘要）
```
2.0.4.577/
├── hyperConnect.exe                      Electron 主程序（UI + 传输编排 + IPC）
└── resources/
    ├── app.asar                          业务代码，含 packages/interconnect
    ├── app.asar.unpacked/dist-electron/native/    三个原生 addon
    └── native-interconnect/win32/        原生互联宿主与 SDK
        ├── MiPcContinuity.exe            原生宿主：--socket / --contextmenu_dropfile
        ├── MiDropTransfer.dll            传输引擎：http::start_client / start_server
        ├── MiDropShellExt.dll            资源管理器右键 COM 扩展
        ├── MiSmartShareDLL.dll           互联 SDK（发现/连接/鉴权）
        ├── MiScreenShare.exe / libmirror.dll   投屏
        ├── dist_clipboard.dll            跨设备剪贴板
        └── micont_service.exe            后台服务（服务名 micont_service）
```

逐文件职责、PE 导出、服务拓扑见 [ARCHITECTURE.md §3](./ARCHITECTURE.md#3-安装布局)。

传输是**局域网内的自定义 HTTP 通道**（TLS 走 libeay32/ssleay32），不是 FTP/SMB，也没有公网中继可复用。

## 2. 通讯链路（摘要）

| # | 链路 | 载体 |
|---|---|---|
| ① | Electron ↔ 原生宿主 | 命名管道 `\\.\pipe\miclaw-interconnect-<hash>`，JSON-RPC 1.0.0 |
| ② | 原生宿主 ↔ 手机 | 局域网 TCP/TLS，MiDrop HTTP + mDNS 发现 |
| ③ | 第二实例 → 首实例 | `windows-file-transfer-port.json` + loopback TCP |
| ④ | 资源管理器 → 宿主 | 共享内存 `Local\MiDropFileMappingObject` |
| ⑤ | 外部脚本 → 主程序 | argv / `hyperconnect://` URL |
| ⑥ | 第三方客户端 → 主进程（只读） | `\\.\pipe\miclaw-interconnect-<hash>` 事件广播（`recv` 用这条） |

每条链路的端点、协议细节与日志证据见 [ARCHITECTURE.md §4](./ARCHITECTURE.md#4-通讯链路)。

## 3. 三个外部入口

| 入口 | 形态 | 适用 |
|---|---|---|
| 命令行（**脚本默认**） | `hyperConnect.exe --miclaw-file-transfer=<绝对路径>`（每个文件重复一次；也支持 `--miclaw-file-transfer <路径>`） | 冷启动 + 已运行时第二实例转发，最稳 |
| URL 协议 | `hyperconnect://transfer?filePaths=<URL 编码的 JSON 数组>`（也可只给单个路径字符串） | 只有一个文件、或不想拼 argv 时；协议已注册到 `hyperConnect.exe "%1"` |
| 资源管理器右键 | COM 扩展写入共享内存 → `MiPcContinuity.exe --contextmenu_dropfile=1` | 手动使用；脚本不便复刻（需还原二进制结构体） |

三者最终都落到 `fileTransferService.openFileTransfer` → 原生发送窗口（840×500 无边框窗口，设备选择）→ `sendFileTransfer(deviceId, paths)`。

## 4. 脚本用法（`src/hyperconnect/hyperconnect.cs`）

```bash
# 在仓库根目录直接跑，不需要任何 shell 包装
dotnet src/hyperconnect/hyperconnect.cs -- info                      # 安装、进程、配对设备、日志、链路
dotnet src/hyperconnect/hyperconnect.cs -- doctor                    # 就绪检查（宿主/隐私/电脑管家冲突/最近日志）
dotnet src/hyperconnect/hyperconnect.cs -- devices                   # 列出可用于 push 的设备
dotnet src/hyperconnect/hyperconnect.cs -- send .\a.pdf .\build --dry-run
dotnet src/hyperconnect/hyperconnect.cs -- send .\a.pdf .\build       # auto：先 CLI，失败回退 URL
dotnet src/hyperconnect/hyperconnect.cs -- send .\a.pdf --method url
dotnet src/hyperconnect/hyperconnect.cs -- push .\a.pdf --device D367017C    # 仅开发版可用，正式版会被安全门拒绝
```

`.cs` 的绝对路径也可以（`dotnet "G:\Code\Github\script\src\hyperconnect\hyperconnect.cs" -- ...`），因此在别的工作目录同样可用。

退出码：`0` 成功 / `1` 环境问题 / `2` 参数错误。`send` 默认触发后读 `logs\main.log` 打印原生侧回执。

`push` 与 `send` 的差别：`send` 只把文件塞进发送窗口，设备要手点；`push` 直接调渲染进程的
`sendFileTransfer(deviceId, paths)`，零点击。**但 `push` 依赖 Chromium 调试端口，安装版会被应用自己的安全门
拦下**（`app.exit(1)`，脚本会打印 `应用拒绝了调试开关…`），所以正式版请用 `send`。
原理与证据见 [ARCHITECTURE.md §12](./ARCHITECTURE.md#12-绕过界面的调用push-的实现)。

行为要点：

- 路径会做绝对化、去重、存在性校验；超过 **200 个**会提前告警并截断（原生侧 `slice(0,200)` 会静默丢弃）。
- 启动前**剥离 `ELECTRON_RUN_AS_NODE`**（见 §6），否则应用会以 Node 模式报 `bad option`。
- 冷启动会抑制主窗口、只弹发送窗口；应用已在跑时由第二实例经 loopback TCP 把 argv 交给首实例后自退。

### 4.2 接收文件（`recv`）

接收是**反方向**：传输由手机发起，PC 没有 argv / URL 入口可以「请求接收」。所以 `recv` 走第三条链路——
连上主进程的命名管道，订阅它本来就在广播的事件：

```bash
# 一直等，每来一个就报设备/进度/落盘路径（窗口别关，最小化可以）
dotnet src/hyperconnect/hyperconnect.cs -- recv

# 自动点「接收」，收完把文件移到 D:\inbox 再退出（脚本串联用）
dotnet src/hyperconnect/hyperconnect.cs -- recv --auto-accept --once --move-to D:\inbox

# 给程序消费：NDJSON 事件流
dotnet src/hyperconnect/hyperconnect.cs -- recv --json --idle 600
```

| 选项 | 作用 |
|---|---|
| `--auto-accept` / `-a` | 确认卡片出现后自动点「接收」（UI Automation，失败会提示手点） |
| `--once` | 收到并完成一个就退出 |
| `--move-to <目录>` | 完成后把收到的文件/目录移过去（重名加 `(n)`，不覆盖） |
| `--open` | 完成后在资源管理器里定位 |
| `--json` | 输出 NDJSON（`ready/incoming/progress/completed/moved/terminal/exit`） |
| `--idle <秒>` | 空闲多久无事件就退出（默认 0 = 一直等） |
| `--no-start` | 应用没运行时不自动启动 |
| `--close-app` | 退出时关掉本次由脚本启动的应用 |

四个前提，缺一个就收不到：

1. **应用必须在运行**。它不常驻（关掉窗口=退出进程），冷启动也只弹发送窗口；`recv` 会自动把它拉起来。
2. 应用内**互联隐私已同意**，且手机与电脑同账号/已配对（`doctor` 可复核）。
3. 传输发起后要在确认卡片上点**「接收」**——这一步官方没有外部入口（打包版禁 CDP），
   `--auto-accept` 是脚本用 UI Automation 找到卡片上的按钮并 Invoke，等价于人点一下；找不到就降级提示手点。
4. 事件里才有落盘路径：单文件给 `receiveFilePath`，多文件只有 `receiveDirectory`，
   脚本按「传输窗口内改动的条目」推断，**不会**把整个接收目录当成一个对象搬走。

退出码：`0` 正常（含 `--once` 完成、Ctrl+C、空闲退出）/ `1` 连不上或应用中途退出 / `2` 参数错误。

> 调试用：设 `HYPERCONNECT_PIPE=\\.\pipe\<自定义名>` 可指向模拟管道回放事件（此时跳过应用检查），
> 便于在没有手机的情况下验证输出与 `--move-to` 行为。

## 5. 协议要点（速查）

```
--miclaw-file-transfer <path>        # 分离写法：下一个参数不以 "-" 开头才认
--miclaw-file-transfer=<path>        # 传多个文件就重复出现，≤200 个

hyperconnect://transfer?filePaths=<URL 编码值>
value = JSON 数组（推荐）或单个路径字符串
```

内部 payload：`{ operationId: "file-transfer:<ms>:<uuid>", fileList: [{ filePath, fileName, fileSize }], totalCount }`，
只保留 `stat` 成功的文件/目录，文件名含非法字符会**整批拒绝**。

第二实例端口文件 `{ port, pid, token }`，`token` 为 64 字符 hex，脚本只读 `port`。

完整数据结构、Electron IPC 通道名、DevDriver 接口见 [ARCHITECTURE.md §7–§8](./ARCHITECTURE.md#7-数据结构)。

## 6. 常见问题

| 现象 | 原因 / 处理 |
|---|---|
| 报 `bad option: --miclaw-file-transfer`，退出码 9 | 环境里有 `ELECTRON_RUN_AS_NODE=1`，脚本已自动剥离；自定义调用需自行清除 |
| 进程启动后秒退，`push` 报「应用拒绝了调试开关」 | 打包版禁用 `remote-debugging-port`/`inspect*`，属应用自带安全门；改用 `send` |
| 进程启动后秒退，`push` 报「应用启动后立即退出」 | 读冲突标记失败被 fail-safe 判成「小米电脑管家冲突」；把 `reg.exe` 从安全策略黑名单移除，`doctor` 可预先检出 |
| 日志出现 `flush suppressed by Xiaomi PC Manager conflict` | 同上，冲突标记读取失败；`doctor` 会报这一项 |
| 手机发了文件、电脑没反应 | 应用没在运行（关窗口即退出）/ 隐私未同意 / 不在同一局域网 / 没点「接收」；`recv` 会把卡点报出来 |
| `recv` 连不上管道 | 应用还在冷启动（等 45s 内重试）、互联服务未就绪、或 `MICLAW_INSTANCE` 多实例隔离导致管道名不同 |
| `--auto-accept` 没点成功 | 卡片还没渲染或 Chromium 无障碍树没激活；按提示手点一次即可（不影响后续事件与落盘路径） |
| 多文件收完只报了目录 | 原生只给 `receiveDirectory`；脚本按改动时间推断具体文件，`--move-to` 不会搬走整个目录 |
| 没反应、日志 `privacy is not agreed` | 首次使用需在应用内同意互联隐私 |
| 只弹小窗口、没有主界面 | 冷启动抑制主窗口属正常设计 |
| 超过 200 个文件被丢掉一部分 | 原生侧硬上限 200，脚本会提前告警并截断 |

日志：`%LOCALAPPDATA%\MI\ContinuityApp\logs\main.log`（编排）、`interconnect-transfer.log`（传输明细，平时为空）。
更多实测细节与日志原文见 [ARCHITECTURE.md §10](./ARCHITECTURE.md#10-实测踩过的坑)。

## 7. 复现分析

分析用的三个小工具（`parse_asar.py` / `pe_probe.py` / `strs.py`）和一个接收回放器（`recv_mock_server.cs`）在
`output/hyperconnect-analysis/`（产物目录，不入库）。回放器配合 `HYPERCONNECT_PIPE` 可在没有手机时自测 `recv`。
用法与常用查询见 [ARCHITECTURE.md §11](./ARCHITECTURE.md#11-复现这套分析)。

## 8. 边界

- 只调用官方已安装组件（进程外调用 + 只读日志），不注入、不 hook、不改安装目录。
- 端口文件里的 `token` 属于本机凭据，不要写进日志或提交到仓库。
- 传输行为仍受应用内隐私授权、账号与设备配对约束；脚本只是"代按右键菜单"。
