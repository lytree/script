# Telegram 工具（src/tdl/）

基于 TDLib 的 Telegram 命令行工具集，全部是 .NET 10 File-Based App（单文件 + `#:` 指令，可直接 `dotnet run`）。
统一用仓库根目录的 `run.ps1` 调用可获得 Tab 补全；子命令后面用 `--` 分隔给程序的参数。

```powershell
. .\run.ps1
run tdlchat list --limit 50
run tdlmedia index --chat @somechannel
```

---

## 1. 前置条件

### 1.1 必填环境变量（User 级别）

| 变量 | 说明 |
| --- | --- |
| `tdl_api_id` | `my.telegram.org` → API development tools 获取 |
| `tdl_api_hash` | 同上 |

缺少时任何 TDLib 命令都会以退出码 `2` 提示。

```powershell
[Environment]::SetEnvironmentVariable('tdl_api_id', '1234567', 'User')
[Environment]::SetEnvironmentVariable('tdl_api_hash', 'abcdef0123456789', 'User')
```

### 1.2 可选环境变量

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `tdl_phone` | 空 | 手机号登录（国际格式 `+8613800138000`）；为空时走 QR 码 |
| `tdl_bot_token` | 空 | Bot Token 登录（`@BotFather` 获取） |
| `tdl_use_message_db` | 关 | `1`/`true` 开启本地消息库。`searchChatMessages` 依赖它 —— **TdlMedia index/split、TdlFindStart 必须开启** |
| `tdl_proxy` | `127.0.0.1:7897` | 代理地址 `host:port` |
| `tdl_proxy_type` | `socks5` | `socks5` / `http` / `mtproto` |
| `tdl_tdlib_verbose` | `0` | TDLib 内部日志级别 `0~5`，排查连接/登录问题时调高 |

### 1.3 首次登录

登录态保存在 `~/.tdl`（数据库 + 文件缓存），登录一次后续复用。

- 直接运行任意需要登录的命令，按提示输入手机号 / 验证码 / 两步密码；
- 或启动 `TdlBotMediaByStart --serve`，通过 HTTP 的 `/auth/*` 端点完成登录（支持手机号、验证码、二步密码、QR、Bot Token）。

> **同一时刻只允许一个进程使用 `~/.tdl/db`。** 多个调用方需要共享同一个会话时，用 `TdlBotMediaByStart --serve` 常驻，
> 其余进程通过 `http://127.0.0.1:8788` 提交任务，不要各自再开一个 TDLib 客户端。

---

## 2. 命令总览

| 入口 | 子命令 | 用途 |
| --- | --- | --- |
| `TdlChat.cs` | `list` / `users` | 列出聊天 / 导出成员 |
| `TdlDelete.cs` | `clear` / `range` | 按内容清理 / 按消息 ID 区间删除 |
| `TdlUpload.cs` | `files` / `folder` | 上传文件或目录 / 按子文件夹分组上传 |
| `TdlForward.cs` | `deep` / `topics` / `json` | 深拷贝转发 / 论坛逐话题转发 / 按标签 JSON 转发 |
| `TdlMedia.cs` | `index` / `download` / `split` / `group` / `find-start` | 媒体索引、下载、按 `/start` 切分、本地分组 |
| `TdlBotMediaByStart.cs` | （无子命令） | 拉取 bot 全部媒体并按 `/start` 分组落盘，支持常驻 HTTP API |
| `TdlWatchLinkExtractor.cs` | （无子命令） | 从频道消息提取「点击观看完整内容」等 bot `/start` 链接 |
| `TdlWatchMediaDownloader.cs` | （无子命令） | 逐条访问 bot `/start` 链接并下载媒体到 by-start 布局 |
| `TdlBotStartProbe.cs` | （无子命令） | 诊断：发送 `/start` 并打印机器人回复与键盘 |
| `TmpRecoverMessages.cs` | （无子命令） | 按消息 ID 探测并补下历史窗口外的媒体 |

各入口都不带参数或带 `--help` 时打印用法。

---

## 3. TdlChat.cs — 聊天与成员

### `list` 列出最近的聊天

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--output` | `table` | `table` 或 `json` |
| `--filter` | 空 | `type=channel;name=Telegram` 形式的过滤，支持 `type/name/username/verified/protected` |
| `--limit` | `200` | 最大数量 |

```powershell
run tdlchat list --limit 50
run tdlchat list --filter "type=channel" --output json
```

### `users` 导出成员 / 订阅者

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--chat` | 收藏夹 | 聊天链接、`@username` 或 ChatId |
| `--output` | `tdl-users.json` | 输出文件 |
| `--raw` | 关 | 附带原始 MTProto 用户数据 |
| `--limit` | `0` | 最大导出数量，`0`=全部 |

```powershell
run tdlchat users --chat @somechannel --output data/users.json
```

> 仅 Supergroup / Channel 支持导出成员。

---

## 4. TdlDelete.cs — 删除消息

### `clear` 按内容清理

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--channel` | 收藏夹 | 频道/群聊链接或用户名 |
| `--contains` | `This channel can't be displayed` | 匹配消息正文/说明中包含的文本 |
| `--silent` | 关 | 不逐条确认，直接删 |
| `--limit` | `0` | 最大处理数量 |

```powershell
run tdldelete clear --channel @somechannel --contains "广告" --silent
```

### `range` 按消息 ID 区间删除

`--from` / `--to` 传 `https://t.me/c/<chat>/<msgId>` 链接，脚本会解析成全局 message id，
扫描出锚点区间内的真实消息后批量删除。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--from` | 必填 | 起始消息链接 |
| `--to` | 必填 | 结束消息链接 |
| `--silent` | 关 | 静默执行 |
| `--batch` | `100` | 每批删除数量 |
| `--dry-run` | 关 | 只扫描并打印命中的 ID |

```powershell
run tdldelete range --from https://t.me/c/123/100 --to https://t.me/c/123/200 --dry-run
```

---

## 5. TdlUpload.cs — 上传

### `files` 上传文件或目录

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--path` | 必填 | 文件或目录，可重复指定 |
| `--chat` | 收藏夹 | 目标聊天 |
| `--topic` | 空 | 论坛主题 ID |
| `--threads` | `8` | 每任务线程数 |
| `--limit` | `4` | 并发任务数 |
| `--caption` | 文件名 | 自定义标题 |
| `--include` | 空 | 白名单扩展名（逗号分隔） |
| `--exclude` | 空 | 黑名单扩展名（逗号分隔） |
| `--rm` | 关 | 上传成功后删除源文件 |
| `--photo` | 关 | 图片按 Photo 发送（默认按 Document） |

```powershell
run tdlupload files --path ./photos --chat @mychannel --photo
```

### `folder` 按子文件夹分组上传

每个子文件夹发一条 header 消息，图片按每 10 张一个相册、视频每 10 个一组，最后补发 `_meta.json`。
文件顺序优先取 `_meta.json` 的 `Files[]`（按 MessageId），否则按文件名排序。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--src` | 必填 | 源根目录（其下每个子文件夹一组） |
| `--chat` | 收藏夹 | 目标聊天（邀请链接会自动加入） |
| `--topic` | 空 | 论坛主题 ID |
| `--parallel` | `1` | 已忽略（固定串行，避免顺序错乱/FloodWait） |
| `--include` | 空 | 白名单扩展名 |
| `--exclude` | 空 | 黑名单扩展名；未指定 include 时默认排除 `json` |
| `--skip-meta` | 关 | 不上传 `_meta.json` |
| `--rm` | 关 | 上传成功后删除源文件夹 |
| `--dry-run` | 关 | 只扫描并统计，不发送 |
| `--from` | 空 | 从第 N 个文件夹开始（1-based） |

```powershell
run tdlupload folder --src ./data/tdl/by-start --chat https://t.me/+XXXX --dry-run
```

---

## 6. TdlForward.cs — 转发

三个子命令共用 `TdlForwardService` 与 SQLite 去重库（`forward-*.db`），重复消息不会二次转发。

### `deep` 浅转发转深度 Copy

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--source` | 收藏夹 | 源频道/群聊 |
| `--limit` | `0` | 最大处理数量 |
| `--comments` | 开 | 是否连同评论一起复制 |

```powershell
run tdlforward deep --source @mychannel
```

### `topics` 论坛群组逐话题转发

读取源群组全部话题，在目标群组按同名话题转发；目标缺少的话题自动创建（General 话题按 General 匹配）。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--source` | `https://t.me/gs1d3g1s5` | 源论坛群组 |
| `--target` | `https://t.me/+_Y2bXsGZzswzMDFl` | 目标群组（邀请链接会自动加入） |
| `--topic` | 空 | 只处理指定名称的话题 |
| `--limit` | `0` | 每个话题最多最近 N 条 |
| `--comments` | 关 | 同时转发评论 |
| `--dry-run` | 关 | 只检查话题与数量 |

```powershell
run tdlforward topics --source https://t.me/xxx --target https://t.me/+yyy --dry-run
```

### `json` 按标签 JSON / 目录 / 历史扫描转发

四种互斥输入（必须且只能选一个）：

- `--json <文件>`：单个标签导出 JSON；
- `--dir <目录>`：目录下每个 JSON 发到同一话题（默认话题名取目录名去掉 `_by_author`）；加 `--per-file-topic` 则每个文件一个独立话题；
- `--source <聊天> --search-tag <标签>`：直接在源聊天历史中扫描 `#标签` 并转发；
- `--source <聊天>`（不带 `--search-tag`）：全量转发该聊天的历史消息到 `--topic` 指定的话题，话题不存在则新建（话题名默认取源聊天标题）。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--json` | 空 | 单个标签 JSON 路径 |
| `--dir` | 空 | 按作者拆分的目录 |
| `--source` | 空 | 源聊天；配合 `--search-tag` 按标签转发，单独使用时全量转发历史 |
| `--search-tag` | 空 | 要扫描的标签（可带 `#`） |
| `--limit` | `0` | `--search-tag` / 全量模式最多扫描最近 N 条 |
| `--target` | `https://t.me/+CDfEHAp_CuNiYjQ1` | 目标链接，支持 `t.me/c/<id>/<topicMsgId>` 指定话题 |
| `--topic` | 空 | 目标话题名（`--json` 默认用文件名；全量模式默认用源聊天标题） |
| `--comments` | 开 | 转发评论 |
| `--per-file-topic` | 关 | 仅目录模式：每个文件一个话题 |
| `--dry-run` | 关 | 只统计分组/评论数、检查话题是否存在 |
| `--delete-topic` | 空 | 删除指定 ForumTopicId 后退出（清理用） |

```powershell
run tdlforward json --json out/xxx_by_tag/素人.json --topic 素人
run tdlforward json --dir out/xxx_by_tag --target https://t.me/+yyy --per-file-topic
run tdlforward json --source @somechannel --search-tag 素人 --dry-run
run tdlforward json --source https://t.me/srqlxm --topic https://t.me/srqlxm --comments false
```

---

## 7. TdlMedia.cs — 媒体索引 / 下载 / 切分 / 分组

这组命令使用 TDLib 的 **JSON 接口**（`TdJsonClient`），产物在 `data/tdl/` 下。

### `index` 建立媒体索引

需要 `tdl_use_message_db=1`（依赖 `searchChatMessages` 检索历史）。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--chat` | 必填 | `@username` 或 ChatId |
| `--output` | `data/tdl/media-index/<chatId>.json` | 输出文件 |
| `--batch` | `100` | 单次拉取消息数（1-100） |
| `--max-messages` | `0` | 最多索引消息数，`0`=全部 |
| `--only-media` | 开 | 只保留含媒体的消息 |

```powershell
run tdlmedia index --chat @somechannel
```

### `download` 按索引下载

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--index` | 必填 | `index` 生成的 JSON |
| `--output` | `data/tdl/downloads/<chatId>` | 下载根目录 |
| `--concurrency` | `4` | 并发数（1-16） |
| `--type` | 空 | 只下载 `Photo` 或 `Video` |
| `--max` / `--limit` | `0` | 最多下载条数 |
| `--skip-existing` | 开 | 目标文件已存在则跳过 |
| `--priority` | `16` | TDLib 下载优先级（1-32） |
| `--start` | `0` | 从第 N 条开始（分段下载） |

落盘规则：`<output>/<Type>/<yyyy-MM>/<yyyyMMdd_HHmmss>_<msgId>.<ext>`。

```powershell
run tdlmedia download --index data/tdl/media-index/0.json --concurrency 6
```

### `split` 按 /start 命令切分目录

把 `download` 产物按「我方发出的 `/start`」切分到独立会话目录，文件是**移动**而非复制。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--index` | 必填 | 媒体索引 JSON |
| `--download-dir` | 必填 | 当前下载目录 |
| `--output` | 必填 | 切分后的根目录 |
| `--chat-id` | 必填 | 用于搜索 `/start` 的聊天 ID |
| `--dry-run` | 关 | 只生成方案，不移动文件 |
| `--limit` / `--start` | `0` | 限制处理的会话数 / 起始会话 |
| `--no-meta` | 关 | 不写 `_meta.json` / `_summary.json` |
| `--remove-empty` | 关 | 删除空的原 Photo/Video 月份目录 |

```powershell
run tdlmedia split --index data/tdl/media-index/0.json --download-dir data/tdl/downloads/0 `
  --output data/tdl/sessions/0 --chat-id 0
```

### `group` 本地分组（纯本地，不登录）

按 Telegram Album ID + 时间聚类把已下载文件分组，可创建目录链接。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--index` | 必填 | 媒体索引 JSON |
| `--download-dir` | 必填 | 已下载目录（含 Photo/Video） |
| `--output` | `data/tdl/grouped/<chatId>` | 输出根目录 |
| `--session-gap` | `30` | 会话分段间隔（分钟） |
| `--no-junction` | 关 | 不建目录链接，只输出 JSON 清单 |
| `--clean` | 关 | 先清空输出目录 |
| `--mode` | `all` | `album` / `session` / `both` / `all` |

```powershell
run tdlmedia group --index data/tdl/media-index/0.json --download-dir data/tdl/downloads/0 --mode album
```

### `find-start` 列出 /start 消息

无选项。需要 `tdl_use_message_db=1`。

```powershell
run tdlmedia find-start
```

---

## 8. TdlBotMediaByStart.cs — 一步到位拉取并分组

把「拉历史 → 按 `/start` 或指定文本分段 → 下载媒体 → 写元数据」合并为一条命令，不依赖本地消息库（走服务端 `getChatHistory`）。

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--chat` | 必填（`--serve` 模式可省） | `t.me` 链接 / `@username` / ChatId |
| `--output` | `data/tdl/by-start/<chatId>` | 输出根目录 |
| `--concurrency` | `4` | 并发下载数（1-16） |
| `--types` | 全部 | `Photo,Video,Document,Animation,Audio,VoiceNote,VideoNote` |
| `--max` | `0` | 最多下载文件数 |
| `--max-messages` | `0` | 最多拉取历史消息数 |
| `--split-text` | 空 | 以匹配该值的消息为分组锚点，可重复指定；不填则按我方 `/start` 分组。锚点文本会作为目录名（如 `0001_拿资源`） |
| `--split-mode` | `start` | `--split-text` 的匹配方式：`start` 前缀 / `contains` 包含 / `regex` 正则（均忽略大小写） |
| `--from-message` | 空 | 只处理该消息及其之后的内容：消息 ID 或 `t.me` 消息链接 |
| `--include-downloaded` | 关 | 连此前已下载过的消息一起重下。默认会扫描 `--output` 目录，按「消息 ID + 文件大小」跳过已落盘的媒体（分段重新编号、换段目录都不会重复下载） |
| `--dry-run` | 关 | 只拉取并打印分组方案 |
| `--overwrite` | 关 | 已存在文件也重新下载 |
| `--priority` | `16` | TDLib 优先级（1-32） |
| `--no-proxy` | 关 | 直连 |
| `--proxy` | 取 `tdl_proxy` | 代理 `host:port` |
| `--no-meta` | 关 | 不写 `_meta.json` / `_summary.json` |
| `--serve` | 关 | 启动常驻 HTTP API |
| `--port` | `8788` | HTTP 端口（仅绑定 127.0.0.1） |
| `--max-jobs` | `1` | 同时执行的任务数；`1`=按提交顺序排队 |

```powershell
run tdlbotmediabystart --chat @haoren004_bot --dry-run
run tdlbotmediabystart --chat @haoren004_bot --concurrency 6

# 私有群按「拿资源」文本消息分组下载（先 dry-run 看分组是否合理）
run tdlbotmediabystart --chat https://t.me/c/4376281494/551 --split-text 拿资源 --dry-run
run tdlbotmediabystart --chat https://t.me/c/4376281494/551 --split-text 拿资源 --concurrency 6
```

### HTTP API 模式

```powershell
run tdlbotmediabystart --serve --port 8788
```

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/health` | 健康检查（含登录状态） |
| GET | `/auth/state` | 登录状态 / QR 链接 |
| POST | `/auth/phone` | `{"phone":"+8613800138000"}` |
| POST | `/auth/code` | `{"code":"12345"}` |
| POST | `/auth/password` | `{"password":"..."}` |
| POST | `/auth/qr` | 申请扫码登录，返回 `tg://login` 链接 |
| POST | `/auth/bot` | `{"token":"..."}` Bot Token 登录 |
| GET | `/me` | 当前账号 |
| GET | `/chats?q=@bot` | 解析聊天 → chatId/title |
| POST | `/preview` | 拉历史并预览分段（不下载） |
| POST | `/jobs` | 创建下载任务（可加 `"wait": true` 同步等待） |
| GET | `/jobs` | 任务列表 |
| GET | `/jobs/{id}` | 任务详情（进度实时刷新） |
| POST | `/jobs/{id}/cancel` | 取消任务 |
| GET | `/jobs/{id}/files` | 已落盘文件清单 |

```powershell
curl http://127.0.0.1:8788/health
curl -X POST http://127.0.0.1:8788/preview -d '{"chat":"@haoren004_bot"}'
```

---

## 9. 频道链接提取与 bot 媒体下载

`TdlWatchLinkExtractor` 从频道消息起点一直拉到最新，提取消息文本实体 / 内联键盘 / 链接预览中的 bot `/start` 链接；`TdlWatchMediaDownloader` 顺序访问这些链接并把 bot 回传的媒体写入 `data/tdl/by-start/<botChatId>/<NNNN>_start_<yyyyMMdd_HHmmss>/`，通过 `_downloaded.json` 台账跳过已下载链接。

| 工具 | 说明 |
| --- | --- |
| `TdlWatchLinkExtractor.cs` | `--link <频道消息链接>` 提取链接（`--all` 输出全部含链接消息，`--max-messages` 限制扫描数） |
| `TdlWatchMediaDownloader.cs` | `--links <json>` / `--test <url>` 顺序下载（`--limit`、`--start`、`--wait`、`--delay`、`--by-start-root`、`--output`） |
| `TdlBotStartProbe.cs` | 传入单条 bot `/start` 链接，打印机器人回复内容与内联键盘，用于排查鉴权拦截 |
| `TmpRecoverMessages.cs` | `--chat <聊天> --ids <消息ID列表>` 探测并可选 `--download`，补下因超时被历史窗口淘汰的消息 |

```powershell
run tdlwatchlinkextractor --link https://t.me/<channel>/<msgNumber> --output data/tdl/watch-links/<channel>_latest.json
run tdlwatchmediadownloader --links data/tdl/watch-links/<channel>_latest.json --wait 90 --delay 3000
run tdlbotstartprobe "https://t.me/<bot>?start=<payload>"
```

> 同一时刻只允许一个 TDLib 进程占用 `~/.tdl/db`，批量任务请顺序运行。

---

## 10. 数据目录与日志

| 路径 | 内容 |
| --- | --- |
| `~/.tdl/` | TDLib 数据库与文件缓存（登录态） |
| `data/tdl/media-index/` | `TdlMedia index` 产出的媒体索引 |
| `data/tdl/downloads/` | `TdlMedia download` 下载的文件 |
| `data/tdl/sessions/` | `TdlMedia split` 按 `/start` 切分后的目录 |
| `data/tdl/grouped/` | `TdlMedia group` 分组结果 |
| `data/tdl/by-start/` | `TdlBotMediaByStart` / `TdlWatchMediaDownloader` 的输出 |
| `data/tdl/by-start/_downloaded.json` | `TdlWatchMediaDownloader` 按链接 URL 去重的台账 |
| `data/tdl/watch-links/` | `TdlWatchLinkExtractor` 提取的 bot `/start` 链接清单 |
| `*.log` | 各命令的运行日志（如 `tdl-upload.log`、`tdl-forward-json.log`） |
| `forward-*.db` | 转发去重记录（SQLite） |

---

## 11. 常见问题

**报错「缺少 tdl_api_id 或 tdl_api_hash」**
按 1.1 节设置 User 级环境变量，新开终端后重试。

**`searchChatMessages` 检索不到历史**
没有开启本地消息库。设置 `tdl_use_message_db=1` 后重新运行（`TdlMedia index/split`、`TdlFindStart` 需要）。

**提示数据库被占用 / 会话互相踢下线**
不要同时运行多个 TDLib 进程。改用 `TdlBotMediaByStart --serve`，其它进程走 HTTP。

**转发脚本报 EF Core 版本不兼容**
入口已把 `Microsoft.EntityFrameworkCore.Sqlite` 固定为 `10.*`；如果本地 `NuGet.config` 指向的源没有 10.x，需要先补包源。

**账号被限制下载 / 大量失败**
降低 `--concurrency`，或间隔一段时间再跑；Telegram 对高频请求会返回 429，脚本内已对部分场景做退避。

---

## 12. 文件结构

```
src/tdl/
├── TdlChat.cs                 # list / users
├── TdlDelete.cs               # clear / range
├── TdlUpload.cs               # files / folder
├── TdlForward.cs              # deep / topics / json
├── TdlMedia.cs                # index / download / split / group / find-start
├── TdlBotMediaByStart.cs      # 媒体拉取 + /start 或文本锚点分组 + HTTP API（入口）
├── TdlWatchLinkExtractor.cs   # 频道消息 → bot /start 链接清单
├── TdlWatchMediaDownloader.cs # bot /start 链接 → by-start 媒体下载 + 去重台账
├── TdlBotStartProbe.cs        # 诊断 bot /start 回复
├── TmpRecoverMessages.cs      # 按消息 ID 探测 / 补下媒体
├── TdlEnv.cs                  # 强类型 API 的会话/登录/日志封装
├── TdlUpdateHandler.cs        # 强类型 API 的 NDJSON 更新处理
├── TdlDownloadTracker.cs      # 下载进度跟踪
├── TdlForwardService.cs       # 转发核心（深拷贝 / 按 ID 转发 / 去重）
├── TdlForwardDbContext.cs     # 转发去重 SQLite 上下文
└── Modules/
    ├── TdlJsonRuntime.cs      # JSON 接口公共辅助（日志 / 取值 / 格式化）
    ├── TdlJsonEventLoop.cs    # JSON 接口会话循环 + 初始化
    ├── TdlChatCommands.cs     # TdlChat 子命令实现
    ├── TdlDeleteCommands.cs   # TdlDelete 子命令实现
    ├── Upload/                # TdlUpload 子命令：TdlUploadFilesCommand / TdlUploadFolderCommand
    ├── Forward/               # TdlForward 子命令：Deep / Topics / Json
    ├── Media/                 # TdlMedia 的 5 条子命令实现
    └── BotMedia/              # TdlBotMediaByStart 的模型 / 流水线 / HTTP 服务
```

开发约定见仓库根目录 [`AGENT.md`](../../AGENT.md)。
