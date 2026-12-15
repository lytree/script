---
name: tdl-botmedia-split-text
description: "用 TdlBotMediaByStart.cs 的 --split-text 按锚点文本（如「拿资源」）把 Telegram 群消息切段并下载媒体，增量跳过已下载消息、校验分组目录与文件完整性。USE FOR: 下载未获取资源的群消息分组、重新下载未下载的、继续未下载的、更新群媒体、按「拿资源」分组下载、补下载新增媒体、tdlsharp 群消息分组下载. DO NOT USE FOR: 普通频道「点击观看完整内容」bot /start 链接下载（use telegram-watch-download）；仅按 /start 分组的 bot 媒体抓取走同脚本但不带 --split-text；索引/按时间搜索/转发/删除消息（use TdlMedia 或 TdlChat/TdlForward/TdlDelete）."
---

# TdlBotMediaByStart `--split-text` 群媒体分组增量下载

## Purpose

用 `src/tdl/TdlBotMediaByStart.cs` 拉取指定聊天（通常是私有群）全部历史消息，按指定文本消息
（例如「拿资源」）作为分组锚点切成语义段，把每段媒体下载到独立目录。
默认按「消息 ID + 文件大小」扫描输出目录自动跳过已下载消息，重复执行同一条命令即可增量补齐新内容。

## When to Use

- 用户给出 Telegram 群消息链接（如 `https://t.me/c/<内部ID>/<消息号>`），要求下载没下过的媒体
- 用户说「重新下载未下载的」「继续未下载的」「更新」「继续」，指的都是**同一条命令重跑做增量**
- 要用文本锚点（如「拿资源」）把群消息分组落盘，或排查分组为空、漏下、重复下载
- 需要核对累计文件数、体积、0 字节残留和新增段目录

## When Not to Use

- 频道消息里「点击观看完整内容」→ bot `/start` 链接逐条下载：用 `telegram-watch-download` skill
- 只是按 `/start` 分组下载 bot 媒体：同一脚本可用，但不要带 `--split-text`
- 媒体索引、按月份/时间搜索下载、split、group、转发、删除消息：用 `TdlMedia` / `TdlChat` / `TdlForward` / `TdlDelete`
- 不要用 `TdlBotMediaByStart --serve` HTTP API 做 `--split-text` 分组：HTTP 接口只按我方 `/start` 切段，不支持 `--split-text`

## Inputs

| Input | Required | Description |
|---|---|---|
| 群链接 `--chat` | Yes | `https://t.me/c/<groupId>/<msgId>` 或 `@username`；消息号只是定位聊天，实际仍扫全量历史 |
| 锚点文本 `--split-text` | Yes | 分组文本，默认前缀匹配；可重复指定；也可用 `--split-mode contains` 或 `regex`（均忽略大小写） |
| 输出根目录 `--output` | 推荐 | 如 `data/tdl/by-start/<群名>`；相对路径按项目根目录解析，不是进程 CWD |
| 运行环境 | Yes | .NET 10；TDLib 已登录（`~/.tdl`，env `tdl_api_id` 等）；代理默认取 env `tdl_proxy`，否则 `127.0.0.1:7897`；本机已装 Git Bash / PowerShell 7 |

## Key Files

- `src/tdl/TdlBotMediaByStart.cs`：入口与 CLI 参数；拉历史、切段、去重、下载、写元数据
- `src/tdl/Modules/BotMedia/BotMediaPipeline.cs`：`BuildSegments`（时间区间切段）、`DirName`、`BuildJobs`、`IndexDownloadedFiles` / `RemoveDownloaded`（增量去重）、`WriteMetaAsync`
- `src/tdl/Modules/BotMedia/BotMediaModels.cs`：`BotMediaPaths.ResolveOutputRoot` 输出根目录解析
- `src/tdl/Modules/BotMedia/BotMediaHttpServer.cs`：HTTP API（仅 `/start` 分组，不含 `--split-text`）
- `src/tdl/README.md` §8：参数表与常见问题

## 数据契约

| 路径 / 命名 | 说明 |
|---|---|
| `data/tdl/by-start/<群名>/` | 输出根目录（由 `--output` 指定） |
| `NNNN_<锚点文本>_<yyyyMMdd_HHmm>/` | 文本锚点段目录；序号从 `0000` 开始；锚点文本取前 20 字符并去掉 `http...` 之后部分 |
| `0000_pre_start/` | 第一个锚点之前的媒体（存在时生成） |
| `.../NNN_<yyyyMMdd_HHmmss>_<消息ID><ext>` | 文件命名：段内序号从 `001` 起、本地时间、消息 ID、扩展名 |
| `.../_meta.json` | 每个非空段的元数据（`Index`/`Label`/`StartMessageId`/`StartDate`/`EndDate`/`FileCount`/`Files` 等） |
| 输出根 `_summary.json` | **仅本次运行**的统计：`TotalSegments`/`NonEmptySegments`/`EmptySegments`/`TotalFiles`/`Completed`/`Skipped`/`Failed`/`DownloadedBytes`/`ElapsedSec`，不是累计值 |

增量去重规则（`BotMediaPipeline.IndexDownloadedFiles` + `RemoveDownloaded`）：

- 扫描 `--output` 递归下所有文件，从文件名末尾 `_<数字>` 解析消息 ID，再结合文件大小（`(Id, Size)`）建索引
- 0 字节文件不计入索引（中断残留重跑时会重新下载）
- `--include-downloaded` 关闭跳过（强制全量重下）；`--overwrite` 则覆盖已存在目标文件
- 段重新编号/换目录不影响去重，因为匹配键是「消息 ID + 大小」而非路径

## Workflow

### Step 1: 查看现有落盘状态并检查 TDLib 数据库锁

```powershell
$out = "data/tdl/by-start/<群名>"
$files = Get-ChildItem $out -Recurse -File -ErrorAction SilentlyContinue |
  Where-Object { $_.Extension -ne ".json" }
"已有文件: $($files.Count)  体积: $([math]::Round(($files | Measure-Object Length -Sum).Sum / 1GB, 2)) GB"
Get-ChildItem $out -Directory -ErrorAction SilentlyContinue | Select-Object -Last 3 -ExpandProperty Name
```

检查是否已有 TDLib 进程占用 `~/.tdl/db`（同一数据库同一时刻只允许一个客户端）：

```powershell
Get-CimInstance Win32_Process |
  Where-Object {
    $_.Name -in @("dotnet.exe", "TdlBotMediaByStart.exe", "TdlWatchMediaDownloader.exe") -and
    $_.CommandLine -match "src/tdl|src\\tdl|TdlBotMediaByStart|TdlWatch"
  } |
  Select-Object ProcessId, ParentProcessId, CreationDate, CommandLine | Format-List

try {
  $fs = [System.IO.File]::Open("$env:USERPROFILE\.tdl\db\td.binlog", "Open", "ReadWrite", "None")
  $fs.Close(); "db: free"
} catch { "db: LOCKED: " + $_.Exception.InnerException.Message }
```

处理原则：

- 无进程且 `db: free`：直接进入 Step 2
- 有其他 TDLib 进程：
  - 先判断它是否在**活跃工作**（CPU/工作集是否增长、输出目录是否有新文件、日志是否在推进）
  - 活跃的（如另一个会话正在跑的下载任务）：**不要直接杀**，先问用户「等待它结束」还是「停止它再跑」；可等待其退出后重跑本任务
  - 长时间空闲/卡住但仍占锁（CPU 几乎不涨、日志无进展）：说明它已卡死阻塞所有 TDLib 调用，可向用户说明后结束该进程再跑
- 不要按 `dotnet.exe` 名字误杀无关的 .NET 服务，必须看命令行确认是 TDLib 脚本

### Step 2: 先 dry-run（首次或换群/换锚点/排查时）

```powershell
dotnet run src/tdl/TdlBotMediaByStart.cs -- `
  --chat "https://t.me/c/<groupId>/<messageId>" `
  --split-text "拿资源" `
  --output "data/tdl/by-start/<群名>" `
  --concurrency 8 `
  --dry-run 2>&1 | Select-String -Pattern '^\[(INFO|WARN|ERROR)|Dry-run|段|会话段'
```

关注输出：

- `共拉取消息: N 条 (媒体 M 条)`
- `找到「拿资源」分割消息: K 条`
- `已排除此前下载过的消息: X 个 (... 索引 Y 个文件)`
- `切分结果: S 段 (空段 E 个), 待下载 F 个文件 / 大小`
- 第一个锚点前有媒体时会警告 `归为 pre_start 段`，属正常现象
- 连续多个相同锚点后面没有媒体会产生大量空段，也属正常，不影响已有文件落位

### Step 3: 执行增量下载

同一条命令去掉 `--dry-run`，后台运行并把日志重定向到 `output/tdl-tree-download-<MMdd>.log`：

```powershell
New-Item -ItemType Directory -Force output | Out-Null
dotnet run src/tdl/TdlBotMediaByStart.cs -- `
  --chat "https://t.me/c/<groupId>/<messageId>" `
  --split-text "拿资源" `
  --output "data/tdl/by-start/<群名>" `
  --concurrency 8 *> "output/tdl-tree-download-$(Get-Date -Format 'MMdd').log"
"exit=$LASTEXITCODE" | Tee-Object -Append "output/tdl-tree-download-$(Get-Date -Format 'MMdd').log"
```

在 agent harness 中以后台任务方式启动并等待完成通知/阻塞读取结果，不要用 busy-poll 反复查进度；等待期间不要并发启动第二个 TDLib 进程。

- 已下载消息会自动跳过，无需 `--from-message`；用户给的链接消息号即使是最新一条，也仍建议全量跑让去重生效
- 常用参数：`--types Photo,Video` 限制类型、`--max N` 限制文件数、`--max-messages N` 限制拉取消息数、`--no-proxy` 直连、`--proxy host:port`
- 若需要只处理某消息之后（排查/补特定区间）：`--from-message <消息ID或t.me消息链接>`
- 并发建议 6–12；下载很慢或频繁失败可降到 2–4，不要超过 16

### Step 4: 收尾核验

```powershell
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$out = "data/tdl/by-start/<群名>"
$log = "output/tdl-tree-download-<MMdd>.log"

# 1) 日志里的 INFO/WARN/ERROR 与汇总
Get-Content $log -Encoding UTF8 | Select-String -Pattern '^\[(INFO|WARN|ERROR)|^exit=' | Select-Object -Last 10
Get-Content $log -Encoding UTF8 | Select-Object -Last 12

# 2) 汇总 JSON（仅本次增量）与累计文件
Get-Content (Join-Path $out "_summary.json") -Raw -Encoding UTF8
$files = Get-ChildItem $out -Recurse -File | Where-Object { $_.Extension -ne ".json" }
"累计: $($files.Count) 个, $([math]::Round(($files | Measure-Object Length -Sum).Sum / 1GB, 2)) GB"
"0字节: $(($files | Where-Object { $_.Length -eq 0 }).Count)"
$files | Group-Object Extension | Sort-Object Count -Descending | ForEach-Object { "$($_.Count) $($_.Name)" }

# 3) 最新段目录及文件数
Get-ChildItem $out -Directory | Select-Object -Last 5 | ForEach-Object {
  $n = (Get-ChildItem $_.FullName -File | Where-Object { $_.Name -ne "_meta.json" }).Count
  "{0}  {1} files" -f $_.Name, $n
}
```

确认项：

- 日志末尾 `下载成功: X`、`失败: 0`、`已存在跳过: 0`（正常增量时跳过发生在下载前）
- 累计文件数 = 上次累计 + 本次新增（0 字节文件为 0）
- 每个非空段有 `_meta.json`，根目录 `_summary.json` 的 `TotalFiles` / `Completed` 只代表**本次**
- 若有失败（exit=1 或 `Failed > 0`），重跑同一条命令即可续传
- 检查无残留 TDL 进程与数据库锁（用 Step 1 的命令确认 `db: free`）

## 排障

### `未能进入 Ready 状态: Timeout`

按顺序排查：

1. **数据库被占用**：其他 TDLib 客户端（`TdlBotMediaByStart` / `TdlWatchMediaDownloader` / `TdlChat` 等）持有 `~/.tdl/db`，后来者会在 180 秒后超时。按 Step 1 查看进程命令行与锁文件
2. **网络/代理抖动**：确认无占用后，可能是当前代理节点到 Telegram 不稳定；等一会儿重跑即可，**不需要重新扫码登录**，别被 `未能进入 Ready 状态` 的提示误导

注意：`curl -x http://127.0.0.1:7897 https://api.telegram.org/` 返回 `000` **不能证明 TDLib 连不上**——TDLib 直连 Telegram DC IP，经常出现 curl 探测 000 但 TDLib 仍能拉历史和下载的情况；以日志里是否出现 `已登录` / `拉取历史消息` 为准。

### 下载中途突然结束、`exit=127` 或进度条停住且日志无报错

常见原因是另一个 TDLib 进程启动了（抢占同一个 `~/.tdl/db`），先启动的客户端可能被挤掉或异常退出；也可能是后台宿主进程被杀。处理：

1. 统计落盘文件数，已下载部分仍然有效
2. 按 Step 1 检查是否有竞争进程，清理卡死/残留的竞争进程（活跃的其他会话任务先询问用户）
3. 重跑同一条命令，去重索引会自动跳过已下载文件（0 字节残留会被重下）

### 编译 `CS2012 ... The process cannot access the file ... VBCSCompiler`

Roslyn 编译服务锁住临时产物，执行：

```powershell
dotnet build-server shutdown
```

然后重跑命令。

### 其他

- 空段多：锚点消息本身可能只是纯文本广告/预告，或连续多条相同锚点；正常
- `已排除 651 个 (索引 652 个文件)`：本地多出的 1 个文件对应消息在服务端已不可见（被删）或历史遗留，通常是上次旧文件，不影响下载；可忽略
- 日志中文乱码：PowerShell 重定向编码问题，不影响执行；读取时加 `-Encoding UTF8` 或先 `[Console]::OutputEncoding = [System.Text.Encoding]::UTF8`
- 以后新增内容：重跑同一条命令即可（增量去重）；不要传 `--include-downloaded`（除非确实要全量重下）

## Validation

- [ ] dry-run 输出有 `已登录`、目标聊天标题与 ChatId、锚点数量、待下载文件数
- [ ] 下载日志 `exit=0`，`失败: 0`，输出目录路径正确
- [ ] 累计文件数 = 旧累计 + 本次 `Completed`；0 字节文件数为 0
- [ ] 新增段目录命名符合 `NNNN_<锚点>_<yyyyMMdd_HHmm>`，每个非空段有 `_meta.json`
- [ ] `_summary.json` 的统计与日志末尾一致（理解它只统计本次增量）
- [ ] 结束后无残留 TDL 进程，`~/.tdl/db` 锁已释放

## Common Pitfalls

| Pitfall | Solution |
|---|---|
| 把另一个 TDLib 进程占锁导致的超时当成登录失效，提示用户重新登录 | 先检查进程与 `td.binlog` 锁；普遍是占用或网络抖动，别急着重新登录 |
| 同时开两个 TDLib 进程 | 同一 `~/.tdl/db` 只允许一个客户端；等锁或征得用户同意后停掉卡死进程 |
| 用 `curl api.telegram.org` 判断 TDLib 不可用 | TDLib 走 DC IP；以日志中 `已登录` / 拉取结果为准 |
| 重复运行出现重复下载 | 默认已按「消息 ID + 大小」去重；确保 `--output` 指向同一个根目录，不要每次换目录 |
| 把 `_summary.json` 的 `TotalFiles` 当累计文件数 | 它只统计本次增量；累计需自行统计输出目录文件数 |
| 用 `--serve` HTTP API 跑 `--split-text` | HTTP 模式只支持 `/start` 分组；带 `--split-text` 必须走 CLI |
| 为了补新内容传 `--include-downloaded` | 默认增量就会跳过已下载；`--include-downloaded` 仅用于强制全量重下 |
| 用 `--from-message` 限制新消息 | 直接全量重跑让去重跳过即可；`--from-message` 只在确实要跳过更早历史时使用，可能导致更早漏下的文件不再补 |
| 中断后直接重跑但残留 0 字节文件 | 0 字节文件不会被计入已下载索引，重跑会自动重新下载覆盖 |
| 把空段当成下载失败 | 没有媒体的锚点段不写目录，属于正常现象 |
| 并发过高导致下载频繁失败/限流 | 降到 `--concurrency 2-6`，间隔重试；失败后直接重跑续传 |
