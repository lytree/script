# 小米互联 HyperConnect · 结构与通讯链路整理

> **版本基线**：本机 `C:\Program Files\MI\HyperConnect\2.0.4.577`（文件版本 2.0.4.577，原生宿主 1.2.0-34）
> **取证方式**：解包 `app.asar` 读业务代码、解析 PE 导出表、静态字符串、注册表，以及 `%LOCALAPPDATA%\MI\ContinuityApp\logs` 运行时日志
> **配套工具**：`hyperconnect.cs`（调用器，用法见 [README.md](./README.md)）

---

## 1. 一句话结论

HyperConnect 是「Electron 外壳 + 原生互联宿主」两层结构：**UI 与传输编排在 Electron 侧，设备发现、鉴权和 MiDrop 传输在原生侧**。外层能拿到的自动化入口只有 argv、`hyperconnect://` 协议、资源管理器右键三个，**都能预填文件、都不能指定目标设备**——最后一步必须在原生发送窗口里点设备。

想「一条命令把文件送到指定设备」在正式版做不到；开发版才开的 DevDriver 接口可以，但 `app.isPackaged` 为真时被禁用（见 §8）。

接收方向更极端：**没有任何外部入口**。手机发起后，PC 端要么点确认卡片，要么在同一个渲染进程里调
`respondToTransfer`。脚本能做的是订阅管道上本来就在广播的事件（§13），再用 UI Automation 代点那张卡片。

---

## 2. 进程与服务拓扑

| 名称 | 类型 | 作用 | 常驻 |
|---|---|---|---|
| `hyperConnect.exe` | 用户进程 | Electron 主程序：UI、传输编排、IPC 集线 | 用时启动 |
| `MiPcContinuity.exe` | 用户进程 | 原生互联宿主/守护：管道服务、右键落点、延迟激活 | 随主程序 |
| `micont_service` | Windows 服务（`XiaoMi Continuity Service`，自动） | 后台互联服务 | 是 |
| `MiPcContinuityService` | Windows 服务（自动） | 原生宿主守护，保活 | 是 |

两个服务都是 **Automatic**，装完即常驻。`hyperConnect.exe` 不常驻——冷启动时只弹发送窗口并抑制主窗口，用完退出。

---

## 3. 安装布局

### 3.1 顶层

```
2.0.4.577/
├── hyperConnect.exe                     Electron 主程序
├── resources/
│   ├── app.asar                         业务代码（UI + packages/interconnect）
│   ├── app.asar.unpacked/dist-electron/native/   三个原生 addon
│   ├── native-interconnect/win32/       原生互联宿主与 SDK（顶层 61 个文件，递归 175 个）
│   ├── libs/miTalkSdk.min.js            消息/通知通道
│   └── python-win/ mingit/ aisearch/ otel-viewer/   内置 Python、Git、本地搜索、OTel
└── ...
```

### 3.2 原生互联目录（`resources/native-interconnect/win32`）

| 文件 | 职责 |
|---|---|
| `MiPcContinuity.exe` | 原生宿主。启动参数：`--socket`、`--contextmenu_dropfile`、`--activate-deferred-interconnect` |
| `MiDropTransfer.dll` | 传输引擎，导出 `http::start_client` / `http::start_server` / `cancel_task` / `duo_screen_http::*` |
| `MiDropShellExt.dll` | 资源管理器右键 COM 扩展，CLSID `{504d69c0-cb52-48df-b5b5-7161829fabc8}` |
| `MiSmartShareDLL.dll` | 互联 SDK：设备发现、连接、鉴权 |
| `micontinuity_sdk.dll` / `micont_rtm.dll` | 互联 SDK 运行时（RTC + 传输） |
| `MiScreenShare.exe` / `libmirror.dll` | 投屏、镜像 |
| `dist_clipboard.dll` | 跨设备剪贴板 |
| `dmsdk.dll` / `IoTApi.dll` / `miss.dll` / `MiSSO.dll` | 设备管理、IoT、账号 SSO |
| `PPCS_API.dll` | 局域网 P2P 穿透 |
| `micont_service.exe` | 后台服务宿主（服务名 `micont_service`） |
| `storage.lyra` / `manifest.json` | 签名资源与版本清单 |

`app.asar.unpacked/dist-electron/native/` 下另有三个 addon：`platform-native-addon`（系统能力桥）、`file-transfer-permission-addon`（目录读取权限）、`datastorage-addon`（本地存储）。

### 3.3 传输引擎导出（`MiDropTransfer.dll`，C++ 修饰名解码）

```cpp
http::start_server(unsigned short port, ClientDelegate&, bool)
http::stop_server(unsigned short) / http::stop_server()
http::start_client(host, ip, port, sn, md5, ClientDelegate&)
http::cancel_task(taskId, ...)
http::set_sn_md5(...)
duo_screen_http::start_server / get_client / destroy_client
```

结论：传输是**局域网内的自定义 HTTP 通道**，TLS 走 `libeay32/ssleay32`，不是 FTP/SMB，也没有可复用的公网中继。

---

## 4. 通讯链路

### 4.1 总览

```
                        ① 命名管道 JSON-RPC              ② 局域网 TCP/TLS
脚本 / 资源管理器 ──────────────────────► hyperConnect.exe ◄──────────────► MiPcContinuity.exe ◄──► 手机 / 平板
      │  argv / URL            │  ③ 第二实例 loopback TCP        （mDNS 发现 + MiDrop HTTP 传输）
      └──── ④ 共享内存 ────────┘
```

### 4.2 链路明细

| # | 链路 | 端点 / 载体 | 协议 | 证据 |
|---|---|---|---|---|
| ① | Electron ↔ 原生宿主 | `\\.\pipe\miclaw-interconnect-<hash>` | JSON-RPC 1.0.0，`serverName=miclaw-desktop` | main.log：`[InterconnectServer] listening on \\.\pipe\miclaw-interconnect-…` |
| ② | 原生宿主 ↔ 手机 | 局域网动态端口 | MiDrop HTTP + TLS，mDNS/UDP 发现 | `MiDropTransfer.dll` 导出 `http::start_server` / `start_client` |
| ③ | 第二实例 → 首实例 | `127.0.0.1:<port>` | 首帧 `token␠JSON(argv)␠`，按空格切帧 | `%LOCALAPPDATA%\MI\ContinuityApp\windows-file-transfer-port.json` |
| ④ | 资源管理器 → 宿主 | 共享内存 `Local\MiDropFileMappingObject` | `MiPcContinuity.exe --contextmenu_dropfile=1` | `MiDropShellExt.dll` 字符串 + 右键注册 |
| ⑤ | 外部脚本 → 主程序 | argv / `hyperconnect://` URL | `--miclaw-file-transfer` | §6 |

补充：原生宿主内部还有一条 `\\.\pipe\C6EA590F-F66E-498F-AEBC-73D9B47CF70A` 的**延迟激活管道**，用于把「应用已在运行时再次右键」的 payload 转发给现有实例。

### 4.3 链路 ①：Electron ↔ 宿主

- 宿主由 Electron 以子进程拉起，带 `--socket` 参数。
- 管道名由固定前缀加哈希组成，同一用户会话内稳定。
- 走 JSON-RPC 1.0.0，握手时声明 `serverName=miclaw-desktop`。
- 所有设备发现、传输状态、剪贴板事件都从这条管道回到 Electron 侧。

### 4.4 链路 ②：宿主 ↔ 手机

- 手机与 PC 在同一局域网，靠 mDNS 发现，实际传输用 MiDrop 自定义 HTTP。
- 传输前要校验 `sn` / `md5`（`http::set_sn_md5`），这是防串台的会话绑定。
- 接收端需同账号或已配对，且设备能力 `capabilities.fileTransfer` 为 true。

### 4.5 链路 ③：第二实例转发

`hyperConnect.exe` 已经是单实例应用。第二次启动时：

1. 新进程读 `windows-file-transfer-port.json`，结构为 `{ port, pid, token }`，`token` 是 64 字符 hex；
2. 连 `127.0.0.1:<port>`，写入 `token␠<argv JSON 数组>␠`；
3. 首实例按空格切帧，取回 argv 并当作自己的启动参数处理；
4. 新进程退出，退出码 0。

所以「应用已在运行」时发文件不会重开 UI，而是把参数塞给现有实例。

### 4.6 链路 ④：右键 → 宿主

`MiDropShellExt.dll` 是 Explorer 进程内 COM 组件。选中文件右键「发送到小米互联」时：

1. 扩展把路径列表序列化进共享内存 `Local\MiDropFileMappingObject`；
2. 启动 `MiPcContinuity.exe --contextmenu_dropfile=1`；
3. 宿主读共享内存还原路径，再走 ② 或转交 ① 给 Electron 弹窗。

脚本不便复刻这条，因为要还原二进制结构体布局。

---

## 5. 一次文件传输的完整时序

以命令行入口为例：

```
argv/URL
  └─► hyperConnect.exe 解析 --miclaw-file-transfer / hyperconnect://transfer
        └─► 绝对化、去重、stat、过滤非法文件名、截断到 200 条
              └─► windowsFileTransferPayload 组装
                    └─► fileTransferService.openFileTransfer(payload)
                          └─► 原生发送窗口（840×500 无边框，列出待发文件）
                                └─► 用户点设备
                                      └─► interconnect.sendFileTransfer(deviceId, paths)
                                            └─► ① 管道 → ② MiDrop HTTP/TLS → 手机
```

关键点：**窗口出现之前全是本地准备，没有任何网络动作**。文件真正开始传，发生在用户点设备之后。

---

## 6. 三个外部入口

### 6.1 命令行（脚本默认，最稳）

```powershell
hyperConnect.exe --miclaw-file-transfer=D:\a.pdf
hyperConnect.exe --miclaw-file-transfer=D:\a.pdf --miclaw-file-transfer=D:\b.jpg
hyperConnect.exe --miclaw-file-transfer D:\a.pdf      # 分离写法：下一个参数不以 - 开头才认
```

- 每个文件重复一次开关，**上限 200 个**，超出部分被 `slice(0,200)` 静默丢弃。
- 支持目录（目录按整体传）。
- 冷启动与已运行两种状态都可用。

### 6.2 URL 协议

```
hyperconnect://transfer?filePaths=<URL 编码的 JSON 数组>
hyperconnect://transfer?filePaths=<URL 编码的单个路径>
```

协议已注册到 `hyperConnect.exe "%1"`。适合单个文件，或不想拼 argv 的场景。多个文件必须用 JSON 数组形式并整体 URL 编码。

### 6.3 资源管理器右键

见 §4.6。手动使用最自然，脚本复刻成本高。

### 6.4 对比

| 入口 | 能指定设备 | 多文件 | 脚本可用性 | 备注 |
|---|---|---|---|---|
| argv | ❌ | ✅（≤200） | 最稳 | 需处理 `ELECTRON_RUN_AS_NODE`（§10） |
| URL | ❌ | ✅（JSON 数组） | 好 | 需整体 URL 编码 |
| 右键 | ❌ | ✅ | 差 | 依赖共享内存二进制布局 |

三者最终都落到 `openFileTransfer` → 发送窗口 → `sendFileTransfer`。

---

## 7. 数据结构

### 7.1 内部 payload（`windowsFileTransferPayload.ts`）

```ts
{
  operationId: "file-transfer:<毫秒时间戳>:<uuid>",
  fileList: [{ filePath, fileName, fileSize }],
  totalCount: number
}
```

只保留 `stat` 成功且是文件或目录的条目；文件名含非法字符会**整批拒绝**，不是跳过单个。

### 7.2 第二实例端口文件

`%LOCALAPPDATA%\MI\ContinuityApp\windows-file-transfer-port.json`

```json
{ "port": 54531, "pid": 22928, "token": "<64 字符 hex>" }
```

`token` 是本机凭据，属敏感信息，脚本只读 `port`。

### 7.3 Electron 内部 IPC 通道名

```
interconnect.openFileTransfer
interconnect.sendFileTransfer
interconnect.sendFileListConfirmed
interconnect.cancelFileTransfer
interconnect.refreshFileTransferDiscovery
interconnect.isFeatureDisabled
```

### 7.4 设备历史

`%LOCALAPPDATA%\MI\ContinuityApp\interconnect\device-history.json`，顶层 `{ version, accounts }`，按账号分组记录设备与 `capabilities`。判断能否接收文件看 `capabilities.fileTransfer`。

---

## 8. DevDriver（唯一能直连指定设备的接口，正式版关闭）

开启条件：

```ts
devDriverEnabled = !app.isPackaged && NODE_ENV === "development"
```

开启后提供：

```
GET  http://127.0.0.1:<port>/xdev/events?since=<seq>
POST http://127.0.0.1:<port>/xdev/send-files
     header: x-dev-driver-token: <token>
     body:   { "targetDeviceId": "D367017C", "paths": ["D:\\a.pdf"] }
```

端口与 token 写在 `%TEMP%\rc-dev-driver.json`。

装了正式版就用不到，仅作为「想自动化到无 UI」的技术路径记录；想走这条路只能自建开发版构建。

---

## 9. 已知上限

| 项 | 值 / 说明 |
|---|---|
| 单批路径数 | 200，超出静默截断 |
| 目标设备 | 无公开参数，必须 UI 选择（或 DevDriver） |
| 接收发起方 | 只能手机发起；PC 侧无 argv/URL/IPC 入口（见 §13） |
| 接收确认 | 必须点卡片上的「接收」（或 UI Automation 代点）；打包版禁 CDP，无进程外 JS |
| 接收前提 | hyperConnect.exe 必须在运行（关窗口即退出进程），且隐私已同意、设备已配对 |
| 接收条件 | 同账号或已配对，且 `capabilities.fileTransfer == true` |
| 网络 | 局域网直连，无公网中继 |
| 文件名 | 含非法字符整批拒绝 |

---

## 10. 实测踩过的坑

1. **`ELECTRON_RUN_AS_NODE=1` 会让调用直接失败**
   从 Electron 系终端（VSCode 终端、各类 AI shell）继承该变量时，`hyperConnect.exe` 以 Node 模式解析参数，输出 `bad option: --miclaw-file-transfer=...` 并以码 9 退出。
   脚本在 `ProcessStartInfo.Environment` 里移除该变量；URL 通道因为 `UseShellExecute` 会继承进程环境，采用临时清除再还原。

2. **「小米电脑管家冲突」会静默吞掉发送窗口**
   应用通过 `reg.exe query` 读 `HKLM\SOFTWARE\MI\HyperConnect\InterconnectConflict` 的 `XiaomiPCManager`。
   **读失败时按冲突处理**（fail-safe），日志表现为 `flush suppressed by Xiaomi PC Manager conflict`。
   受限 shell / 沙箱里 `reg.exe` 被拦就会误判——这也是受限环境里截不到窗口的真实原因。`doctor` 会检查该项。

3. **首次使用需同意互联隐私**
   否则日志出现 `Interconnect SDK start skipped because privacy is not agreed`，任何发送都不会真正开始。

4. **冷启动抑制主窗口是正常的**
   日志 `suppressing initial main window`，只弹 840×500 的发送窗口，属设计行为。

5. **日志位置**
   `%LOCALAPPDATA%\MI\ContinuityApp\logs\`：`main.log`（编排层，最有信息量）、`interconnect-transfer.log`（传输明细，平时为空）。

6. **调用方式：直接 `dotnet <脚本>.cs`**
   .NET 10 的 file-based app 支持 `dotnet path/to/app.cs -- args` 直接执行（首次会编译并缓存，之后秒开），
   因此不需要 `run.ps1`、不需要点源、也不依赖 PowerShell。仓库里其他脚本仍可用 `run.ps1` 走 Tab 补全，这是可选项而非前置条件。

---

## 11. 复现这套分析

分析脚本放在 `output/hyperconnect-analysis/`（产物目录，不入库）：

| 脚本 | 作用 |
|---|---|
| `parse_asar.py` | 解析 `app.asar` 头并解包 js/json 到 `asar/` |
| `pe_probe.py` | 纯 Python 读 PE 导出/导入表，不需要 dumpbin |
| `strs.py` | 按正则提取 ASCII / UTF-16 字符串，找管道名、CLSID、命令行开关 |
| `recv_mock_server.cs` | 模拟主进程，在 `\\.\pipe\<name>` 上回放 `transferArrived → progress → completed`；配合 `HYPERCONNECT_PIPE` 可在没有手机的情况下自测 `recv` |

常用查询：

```bash
python pe_probe.py ".../native-interconnect/win32/MiDropTransfer.dll"
python strs.py "pipe|CLSID|miclaw" ".../MiPcContinuity.exe"
python parse_asar.py
grep -o -E ".{200}sendFiles.{300}" output/hyperconnect-analysis/asar/dist-electron/main.js
```

---

## 12. 绕过界面的调用（push 的实现）

目标：**不点设备也能发**。做法不是逆向传输协议，而是复用界面自己的调用链。

### 12.1 反编译结论

`preload.cjs` 把互联能力整体暴露给渲染进程：

```js
exposeInMainWorld("electron", {
  interconnect: {
    listFileTransferDevices: () => ipcRenderer.invoke("interconnect:listFileTransferDevices"),
    sendFileTransfer: (deviceId, paths) => ipcRenderer.invoke("interconnect:sendFileTransfer", deviceId, paths),
    openFileTransfer: (payload) => ipcRenderer.invoke("interconnect:openFileTransfer", payload ?? {}),
    ...
  }
})
```

主进程的 handler 直接调用传输服务，**不经过发送窗口**：

```js
ipcMain.handle("interconnect:sendFileTransfer", async (event, deviceId, paths) => {
  const files = await resolvePaths(paths);
  const r = await fileTransferService.sendFileTransfer(deviceId, files);
  if (!r.accepted || !r.operationId) return r;
  ...
  return r;   // { accepted, operationId }
})
```

也就是说：只要能在渲染进程里执行这段 JS，就能指定 `deviceId` 发送。

### 12.2 实现方式

1. 以 `--remote-debugging-port=9333 --remote-allow-origins=http://127.0.0.1` 启动 `hyperConnect.exe`；
2. GET `http://127.0.0.1:9333/json/list`，挑 `type=page` 且非 `devtools://` 的 target；
3. WebSocket 连 `webSocketDebuggerUrl`，发 `Runtime.evaluate`（`awaitPromise` + `returnByValue`）；
4. 页面里执行：

```js
const api = window.electron.interconnect;
const devs = await api.listFileTransferDevices();
const dev = devs.find(d => String(d.id ?? d.deviceId) === "D367017C");
const res = await api.sendFileTransfer(dev.id, ["C:\\path\\a.apk"]);
```

对应命令（.NET 10 file-based app，直接跑 `.cs`，不需要 PowerShell 或 run.ps1）：

```bash
dotnet src/hyperconnect/hyperconnect.cs -- push .\a.apk --device D367017C
```

### 12.3 前提与限制

| 项 | 说明 |
|---|---|
| **打包安全门** | **致命**：`main.js` 在 `app.isPackaged` 时拒绝 `remote-debugging-port` 等 5 个开关并 `app.exit(1)`（见 §12.4）。安装版因此用不了 CDP |
| Electron 进程 | 必须存在。API 由 preload 注入，没有它就没有入口 |
| 调试端口 | 只对**本次启动**的实例有效；已在运行的实例不会补开端口，需 `--restart` 或先从托盘退出 |
| 冲突检查 | 与 UI 路径相同，`reg.exe` 读冲突标记失败会让应用直接退出（见 §10） |
| 设备在线 | `listFileTransferDevices()` 只返回当前可发现的设备；离线会报「未找到目标设备」 |
| 隐私同意 | 未同意时 `privacyPaused` 会让设备查询直接返回空数组 |

### 12.4 实测：打包态直接拒绝调试开关

`resources/app.asar` 的入口里（`dist-electron/main.js` 开头几十行内）有这么一段：

```js
var Pe = ["remote-debugging-port","remote-debugging-pipe","inspect","inspect-brk","inspect-wait"];
function Ur(){
  q.isPackaged && (
    process.env.NODE_ENV = "production",
    delete process.env.ELECTRON_START_URL,
    delete process.env.NODE_OPTIONS,
    (Pe.some(e => q.commandLine.hasSwitch(e))
     || [...process.argv, ...process.execArgv].some(e => Pe.some(t => e === `--${t}` || e.startsWith(`--${t}=`))))
      && (console.error("[security] Debugging switches are unavailable in packaged applications."), q.exit(1))
  );
}
Ur();
```

于是 `hyperConnect.exe --remote-debugging-port=9333` 的真实结果是：

```
启动 hyperConnect.exe（带调试端口 …）…
[security] Debugging switches are unavailable in packaged applications.
✗ 调试端口 9333 在 12s 内未就绪：由于目标计算机积极拒绝，无法连接。(127.0.0.1:9333)
  应用拒绝了调试开关：… 打包状态下命中即 app.exit(1)
```

argv 与 `app.commandLine.hasSwitch` 两处都查，无法用别名/环境变量绕过；`--remote-allow-origins` 不在黑名单里，
但缺了 `remote-debugging-port` 也没有可连的端口。结论：**正式版没有可用的进程外 JS 执行入口**，
`push` 只在开发版构建（`isPackaged === false`）上成立，脚本保留它是为了留一条技术路径。

### 12.5 为什么不做「纯原生、完全不启 Electron」

逐项验证过，原生目录里没有可用入口：

| 组件 | 证据 | 结论 |
|---|---|---|
| `MiPcContinuity.exe` | 导入表无 `CreateWindowEx`/`RegisterClass`；字符串含 `contextmenu_dropfile launch: launching hyperConnect.exe from install dir` | 无 UI，右键路径也是转交 Electron |
| `micont_service.exe` | 只导入 `HeapAlloc`/`ShellExecuteA`/事件等待，无网络 API | 保活/看护，不做传输 |
| `MiSmartShareDLL.dll` | 导出 `GetMiDropBusiness` 返回 C++ 抽象类 `IMiDropBusiness`，另有 `InitMiSmartShare` | 需要账号/配对上下文与虚表调用，等价于重写客户端 |
| `MiDropTransfer.dll` | `http::start_client(host, ip, port, sn, md5, delegate&)` | 需要会话 `sn`/`md5` + TLS + 自定义帧，属逆向协议 |

结论：原生侧没有可编程入口；Electron 侧的 CDP 又被打包安全门挡住（§12.4）；DevDriver 只在开发构建里开启（§8）。
所以正式版能达到的「最少交互」是：脚本把文件预填进原生发送窗口，人点一次设备。

## 13. 接收链路（`recv` 的实现）

发送有 argv / `hyperconnect://` / 右键三个外部入口，**接收一个都没有**：手机发起传输，PC 端的「接收」是渲染进程里
一次 IPC 调用。所以 `recv` 不复刻协议，只做两件事：**订阅事件** + **代点按钮**。

### 13.1 为什么第三方能收到事件

`InterconnectService` 用 `JsonRpcServer` 在 `\\.\pipe\miclaw-interconnect-<md5(username[:instance])>` 上做 RPC 服务端
（`serverName=miclaw-desktop`，`protocolVersion=1.0.0`），原生宿主以 `clientId=continuity-runtime` 连上来。
关键在广播方式：

```js
emit(e, t) { const f = aBe(e, t); for (const s of this.sessions.values()) s.handshaked && this.sendToSession(s, f); }
```

`emit` 遍历**所有**已握手会话，而不是只发给默认客户端。所以再挂一个第三方客户端（`clientName=hyperconnect-cli`），
就能与原生宿主并行收到同一批通知，对原链路无副作用（`connectionChanged` 只认 `continuity-runtime`，
`onClientConnection` 里过滤了）。

帧格式与握手（`FrameCodec.ts` / `JsonRpcServer.ts`）：

```
帧 = 4 字节大端长度 + UTF-8 JSON（上限 16 MiB）

→ {"jsonrpc":"2.0","id":"<uuid>","method":"system.handshake",
   "params":{"protocolVersion":"1.0.0","clientName":"hyperconnect-cli",
             "clientVersion":"0.1.0","capabilities":["binary-channel"]}}
← {"jsonrpc":"2.0","id":"<uuid>","result":{"protocolVersion":"1.0.0",
   "serverName":"miclaw-desktop","serverVersion":"2.0.5.610","capabilities":[...]}}

← {"jsonrpc":"2.0","method":"interconnect.transferArrived","params":{...}}   // 事件（无 id）
```

服务端只注册了 `interconnect.hello / ping / login / logout` 四个 handler，`interconnect.*` 的其余方法都是
**服务端 → 原生宿主**方向的调用，第三方客户端调用会得到 `-32601 Method not found`。
所以能做「读」不能做「写」——这也解释了为什么没有进程外的「接收」入口。

### 13.2 事件字段

| 事件 | 关键字段 |
|---|---|
| `interconnect.transferArrived` | `operationId`、`deviceId`、`deviceName`、`fileCount`、`fileName`、`fileType`、`savePath`、`thumbnailData` |
| `interconnect.transferProgress` | `operationId`、`direction`(`receive`)、`status`(`pending/running/transferring/waitingPeerConfirm/completed/failed/cancelled/rejected`)、`progress`、`currentSize`、`totalSize`、`savePath`、`receiveDirectory`、`receiveFilePath`、`fileCount`、`fileName` |
| `interconnect.transferHotspotConfirmRequired` | `operationId`、`deviceId`、`role`(`receive`) |

`receiveFilePath` **只在单文件完成时**给；多文件只给 `receiveDirectory`。脚本因此按「传输窗口内改动的条目」
推断具体文件，避免把整个下载目录当成一个对象搬走。

### 13.3 「接收」按钮在哪

`MidropNotificationController.handleTransferArrived` 会弹一张确认卡片：

```js
await this.showNotification({ ruleKey, scopeKey: operationId, ...,
  buttons: [{ id: "accept", textKey: "midrop.transfer.action.accept" },   // zh: 「接收」
            { id: "reject", textKey: "midrop.transfer.action.reject" }],   // zh: 「拒绝」
  progress: { visible: false, percent: 0 }, timeoutMs: "never" })
```

卡片不是 Windows toast，而是一个 **Electron 小窗**（`AdaptiveNotificationHost`）：

```js
new BrowserWindow({ width: 380, height: 88..132, frame:false, transparent:true, hasShadow:false,
  show:false, skipTaskbar:true, alwaysOnTop:true, focusable:false, backgroundColor:"#00000000",
  webPreferences: { sandbox:true, contextIsolation:true, devTools: isDev, preload: notificationPreload } })
→ loadFile("../dist/index.html", { query: { window: "adaptiveNotification" } })
```

点按钮 → 渲染进程发 IPC(`CLOSE`, `"action:accept"`) → `dispatchAction` → `accept()` →
`interconnectService.respondToTransfer({ operationId, accept: true })`（服务端 → 原生宿主的 `interconnect.respondToTransfer`）。

因为 `focusable:false`，键盘点不动；又因为没有 CDP（§12.4），进程外唯一能「按」的方式是
**Windows UI Automation**：脚本按进程 id + 窗口尺寸（≤700×460、`Chrome_WidgetWin_1`）找出这张卡片，
再在它的无障碍树里找名字为「接收 / 接受 / Receive / Accept」的按钮，`InvokePattern.Invoke()`；
Invoke 不可用时退化为把鼠标移到按钮矩形中心点一下。找不到就提示手点——与 `send` 必须点设备是同一层次的妥协。

> Chromium 的 UIA 树是**按需激活**的：第一次查询往往只能看到窗口框架，等 1~2 秒后 web 内容才出现。
> 脚本因此以 250ms 间隔重试，直到超时（`--accept-wait`，默认 8s）。

### 13.4 2.0.5.610 复核结论

| 项 | 2.0.4.577 | 2.0.5.610 |
|---|---|---|
| 管道名 / 帧格式 / 握手 | 同 | **同** |
| 事件名与字段 | 同 | **同**（新增 `transferHotspotDisconnectConfirm` 等方法，不影响接收） |
| 打包态拒绝调试开关 | `main.js` 内 `Pe` 黑名单 | 挪到 **`quickLock.js`**（pre-main 入口），黑名单与 `app.exit(1)` 不变 |
| 实测 | `push` 被拒 | 带 `--remote-debugging-port=9333` 启动即打印 `[security] Debugging switches are unavailable in packaged applications.` 并以 1 退出 |

即：`recv` 的读链路在 2.0.5 上依旧成立；`--auto-accept` 仍然只能靠 UI Automation，不能靠 CDP。

### 13.5 本机实测

- `recv --no-start`：应用未运行 → 直接报「接收端必须由 hyperConnect.exe 完成」。
- `recv`（自动启动）：应用在本机构建环境里启动即崩（`exit 0x80000003` + `GPU process exited unexpectedly`），
  脚本把退出码、hex、应用 stderr 尾部一起打出来，便于区分「安全门 / 冲突标记 / 崩溃」。
- 管道客户端另用模拟服务端做了端到端自测：握手 → `interconnect.hello` → `transferArrived` →
  `transferProgress(20/40/60/80/100)` → `completed`，`--move-to` 正确移动单文件与多文件（含空格文件名）。

## 14. 边界

- 只调用官方已安装组件：进程外启动 + 只读日志，**不注入、不 hook、不改安装目录**。
- 端口文件里的 `token` 属本机凭据，不要写进日志或提交仓库。
- 传输仍受应用内隐私授权、账号与设备配对约束；脚本只是「代按右键菜单」。
- 小米升级版本后路径、管道名、参数开关都可能变，升级后先跑 `doctor` 复验。
