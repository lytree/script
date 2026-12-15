---
name: telegram-watch-download
description: "Extract Telegram channel 「点击观看完整内容」 bot-start links and sequentially download media through each bot, placing files into the TDL split-by-start layout with URL-ledger deduplication. USE FOR: 提取频道「点击观看完整内容」链接、bot /start 下载媒体、继续下载未下载的、重新获取新的、按 start 拆分目录、避免重复下载、把新下载和 TDL 按 start 拆分的文件放一起. DO NOT USE FOR: 普通 Telegram 媒体索引/按时间搜索/搬运（use TdlMedia index/download/split）或转发、删除消息."
---

# Telegram Watch Link → Bot Start 媒体下载

## Purpose

从 Telegram 频道某条起始消息拉到最新消息，提取「点击观看完整内容」对应的 bot start 链接
（`https://t.me/<bot>?start=<payload>`），逐条向 bot 发送 `/start <payload>`，等待机器人回传媒体并下载。
输出直接写入 TDL「按 start 拆分」的目录结构（`data/tdl/by-start/<botChatId>/<NNNN>_start_<时间>/`），
通过台账 `_downloaded.json` 避免以后重复下载。

## When to Use

- 用户给出频道消息链接（如 `https://t.me/jingji021/18144`），要求从该消息到最新消息批量下载媒体
- 用户说「继续下载未下载的」「重新获取新的」「和 TDL 按 start 拆分的文件放一起」「记录已下载的避免重复下载」
- 需要诊断某条 bot start 链接为什么没回媒体（鉴权拦截等）

## When Not to Use

- 只是对已有会话做媒体索引、按月份/时间下载、split、group、find-start：用 `src/tdl/TdlMedia.cs`
- 不是「点击观看完整内容」类 bot start 链接的普通频道消息下载

## Inputs

| Input | Required | Description |
|---|---|---|
| 频道起始消息链接 | Yes | `https://t.me/<channel>/<messageNumber>`，如 `https://t.me/jingji021/18144` |
| 起始消息的 TDLib 消息号 | No | 首次运行脚本会解析并打印，后续以 `latest.json` 里的 `StartMessageId` 为准 |
| 运行环境 | Yes | 本机已安装 .NET 10；TDLib 已登录（`~/.tdl` 数据库，env `tdl_api_id`、`tdl_phone` 已配置）；仓库 `NuGet.config` 源可用 |

## Key Files

- `src/tdl/TdlWatchLinkExtractor.cs`：从频道起始消息扫描到最新，提取开始链接，生成 JSON
- `src/tdl/TdlWatchMediaDownloader.cs`：逐条访问 bot start 链接、顺序下载、写入 by-start 结构、维护台账
- `src/tdl/TdlBotStartProbe.cs`：诊断脚本，发送 `/start` 并打印机器人回复内容与内联键盘
- `src/tdl/Modules/Media/TdlMediaSplitCommand.cs`：TDL 按 start 拆分布局参考（目录与文件命名规则）

## 数据契约

| 路径 | 说明 |
|---|---|
| `data/tdl/watch-links/<channel>_latest.json` | 全量链接清单（每次重新提取时覆盖） |
| `data/tdl/watch-links/<channel>_new.json` | 仅本轮新增的链接（可选，用于只跑增量） |
| `data/tdl/by-start/_downloaded.json` | **去重台账**，key = 链接 URL，value = MessageId / SegmentDir / FileCount / TotalBytes / CompletedAt |
| `data/tdl/watch-downloads/<channel>/progress.json` | 进度：`Completed`/`Failed` 消息 ID 集合（与输出目录解耦） |
| `data/tdl/by-start/<botChatId>/<NNNN>_start_<yyyyMMdd_HHmmss>/` | 每条链接一个段目录，botChatId 来自 `searchPublicChat` |
| `data/tdl/by-start/<botChatId>/<NNNN>_start_.../NNN_<原文件名>` | 媒体文件；无原名时为 `NNN_<两位序号>.<ext>` |
| `data/tdl/by-start/<botChatId>/<NNNN>_start_.../_meta.json` | 段元数据，含 `SourceUrl`（台账回填依赖它） |

命名与 TDL split 一致：

- 段序号 = 该 bot 会话目录下已有 `^\d{4}_` 前缀最大值 + 1
- 段标签 `start_<频道消息时间 yyyyMMdd_HHmmss>`（test 模式用当前时间）
- 文件序号从 `001` 起，`{seq:D3}_{原文件名}`
- 每条链接独立一个段目录；不要把多条链接塞进同一个旧段

台账去重逻辑（`TdlWatchMediaDownloader.cs`）：

- 启动时从 `by-start/*/*/_meta.json` 的 `SourceUrl` 自动回填台账
- 待处理 = 不在 `progress.Completed` 且不在 `_downloaded.json` 的链接
- 单文件层面：目标文件存在且非空则跳过复制
- 因此重复运行、增量运行、迁移目录后都不会重复下载

## Workflow

### Step 1: 确认没有其他 TDLib 任务在跑

TDLib 同一数据库目录 `C:\Users\<user>\.tdl` **不能同时开两个客户端**，否则后启动的会报
`未能进入 Ready 状态: Timeout`。先检查：

```powershell
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
  Where-Object { $_.CommandLine -like '*src/tdl/*' } |
  Select-Object ProcessId, CommandLine
```

- 如果只有本任务：继续
- 如果有其他 TDLib 任务（如 `TdlBotMediaByStart.cs`）：**不要直接杀**，先问用户等待还是停止；用户选等待时可后台排队：

```powershell
while (Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
  Where-Object { $_.ProcessId -eq <PID> -or $_.CommandLine -like '*<OtherScript>.cs*' }) {
  Start-Sleep -Seconds 10
}
Start-Sleep -Seconds 5
dotnet run src/tdl/TdlWatchMediaDownloader.cs -- --links "data\tdl\watch-links\jingji021_latest.json" --wait 90 --delay 3000 *> "output\tdl\watch-continue.log"
```

### Step 2: 重新提取频道链接（到最新消息）

```powershell
dotnet run src/tdl/TdlWatchLinkExtractor.cs -- --link "https://t.me/<channel>/<msgNumber>" --output "data\tdl\watch-links\<channel>_latest.json"
```

记录输出中的 `起始消息 Id`、`扫描 N 条消息`、`命中 M 条含链接消息`。
需要时对比旧清单与台账，统计新增数/未下载数：

```powershell
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$j = Get-Content "data\tdl\watch-links\jingji021_latest.json" -Raw -Encoding utf8 | ConvertFrom-Json
$l = Get-Content "data\tdl\by-start\_downloaded.json" -Raw -Encoding utf8 | ConvertFrom-Json
$ledger = @{}; $l.PSObject.Properties | ForEach-Object { $ledger[$_.Name] = $true }
foreach ($it in $j.Items) { foreach ($lk in $it.Links) { if ($lk.Url -like '*?start=*' -and -not $ledger.ContainsKey($lk.Url)) { "#$($it.MessageId) $($lk.Url)" } } }
```

### Step 3: 下载未下载的链接

直接用全量 `latest.json` 跑即可，脚本会用台账自动跳过已完成的：

```powershell
dotnet run src/tdl/TdlWatchMediaDownloader.cs -- --links "data\tdl\watch-links\<channel>_latest.json" --wait 90 --delay 3000 *> "output\tdl\watch-continue.log"
```

- 在后台运行并重定向日志，向用户报告 PID 和日志路径，不要轮询
- 必须**顺序**执行（`--delay` 默认 3000，脚本本身逐条处理），不要并行触发 bot
- 机器人发送的文件夹约 10 分钟后自动删除，所以发现失败不要拖延重试
- 常用参数：`--test <url>` 单链接测试、`--output <chatRoot>` 显式指定某个 bot 会话的拆分根目录、`--limit N`、`--start N`、`--by-start-root <dir>`

### Step 4: 收尾核验

- 看日志末尾 `全部处理完毕。成功 X，失败 Y` 和 `输出根目录`
- 统计 `progress.json` 的 Completed/Failed、`_downloaded.json` 条数，确认一致
- 若某消息成功后仍残留在 `progress.Failed`，从 Failed 中移除该 ID
- 列出新增段目录核对文件数和大小，向用户汇报段号范围

## 中断恢复与排障

### 进程被中断（退出码 -1）

重新跑之前先清理**没有 `_meta.json` 的不完整段**，否则重跑会占用新序号产生重复段：

```powershell
Get-ChildItem "data\tdl\by-start\<botChatId>" -Directory |
  Where-Object { $_.Name -match '^\d{4}_' -and [int]$_.Name.Substring(0,4) -ge <新段起始序号> -and -not (Test-Path (Join-Path $_.FullName '_meta.json')) } |
  ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
```

未完成的链接不在 `Completed`/台账中，重跑会自动重新处理。

### 迁移旧格式下载目录到 by-start

旧下载目录（如 `watch-downloads/<channel>/<yyyyMMdd_HHmmss>_<msgId>/`）可迁移为段目录：

1. 取该 bot 会话目录当前最大段号 + 1
2. 目录改名为 `<序号:D4>_start_<yyyyMMdd_HHmmss>`
3. 文件改名为 `{seq:D3}_<去掉原两位前缀后的文件名>`
4. 写 `_meta.json`，**必须包含 `SourceUrl`**，台账才能在下次启动时回填

### bot 返回文本、没有媒体（鉴权拦截）

失败日志显示 `机器人回复中没有媒体` 时，用诊断脚本查看机器人回复和内联键盘：

```powershell
dotnet run src/tdl/TdlBotStartProbe.cs -- "https://t.me/<bot>?start=<payload>"
```

已知拦截类型：

- 要求关注频道 / 加入群组后才能查看（消息里有 `t.me/...` 按钮或「点击我已加入」）
- 要求加入群组或消耗银币，并给出 `https://t.me/epan?start=...` 分享链接
- 加入频道/群组属于账号操作，**必须先征得用户同意**，不要自动加入

### 其他

- `未能进入 Ready 状态: Timeout`：先按 Step 1 检查其他 TDLib 进程
- 日志中文乱码是重定向编码问题，不影响执行；读取时用 `-Encoding utf8` 或设置 `[Console]::OutputEncoding`
- 运行前确认 `.sqlite`/TDLib 数据库未被其他脚本占用；同一时间只跑一个 `src/tdl` 任务

## Validation

- [ ] 提取脚本输出 `已保存`，`latest.json` 含目标起始消息之后的链接
- [ ] 下载器日志出现 `本次待处理 N 条`，且 N = 未在台账/进度中的链接数
- [ ] 日志末尾给出成功/失败统计与输出根目录
- [ ] `_downloaded.json` 条数 = `progress.json` 的 `Completed` 条数（清理过期 Failed 后）
- [ ] 新增段目录均有 `_meta.json` 且 `Files` 非空，无缺少 `_meta.json` 的残留段
- [ ] 重跑一次时 `本次待处理 0 条`（除已知鉴权失败链接外），证明不会重复下载

## Common Pitfalls

| Pitfall | Solution |
|---|---|
| 两个 TDLib 客户端同时启动导致 Ready 超时 | 先检查 `dotnet.exe` 进程，等待或经用户同意后停止另一个 |
| 中断后直接重跑产生重复段 | 先删除新序号范围内无 `_meta.json` 的不完整段目录 |
| 手动迁移目录后仍重复下载 | 迁移时写入含 `SourceUrl` 的 `_meta.json`，让台账能回填 |
| 把多条链接放进同一个段 | 每条链接独立一个 `<NNNN>_start_<时间>` 段目录 |
| 并行下载导致文件夹过期 | 保持逐条顺序处理，失败尽快重试 |
| 自动加入频道/群组 | 先向用户说明拦截条件和目标频道/群组，得到确认再操作 |
| 成功后仍留在 `progress.json` 的 `Failed` | 从 `Failed` 中移除已在 `Completed` 的 ID |
