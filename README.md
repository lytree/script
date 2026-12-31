# script

`lytree/script` —— 个人脚本仓库：主体是 **.NET 10 File-Based App** 工具集（单文件 `.cs` + `#:` 指令，直接 `dotnet run`），另含自维护油猴脚本、Windows 环境脚本和第三方脚本索引。

## 快速开始

统一入口是 `run.ps1`（PowerShell 7+，支持 Tab 补全）：

```powershell
. .\run.ps1
run btsou list              # basename 模糊匹配 → src/search/btsou.cs
run src/search/btsou.cs --help
```

也可以直接执行：`dotnet run src/search/btsou.cs -- list`。更完整的操作说明见 [`AGENT.md`](AGENT.md)；不想 clone 可直接[用 vscode.dev 在线打开本仓库](https://vscode.dev/github/lytree/script)。

## 目录结构

| 路径 | 内容 |
| --- | --- |
| `src/` | 按功能分类的 C# 脚本；共享实现放各目录 `Modules/`，用 `#:include` 引入 |
| `browser/` | 3 个自维护油猴脚本（发布源）+ 6 个上游脚本的只读镜像与同步工具 |
| `install-wsl-kali/windows/` | Windows 环境配置脚本 + winget 安装配置 |
| `scripts/` | 仅余 `LICENSE`（自维护脚本的 MIT 许可） |
| `demo/`、`lib/`、`models/`、`data/`、`output/` | 示例、共享代码、模型、运行时数据与产物（不是代码目录，别塞脚本） |

## 油猴脚本（browser/）

通过 `main` 分支 raw 地址发布，该地址同时是 `@downloadURL` 与 `@updateURL`，**装一次即可自动更新**。需先装 [Tampermonkey](https://www.tampermonkey.net/) 或 Violentmonkey；**同一功能的脚本只装一个**。

| 脚本 | 版本 | 安装 | 功能 |
| --- | --- | --- | --- |
| Get Microsoft Rewards (修复/增强版) | 1.2.2 | [安装](https://raw.githubusercontent.com/lytree/script/main/browser/get-microsoft-rewards.user.js) | 微软 Rewards 自动助手：本地搜索、每日活动、自动签到、阅读任务；业务日期按 PT 计算，浮动图标可拖拽 / 双击复位 |
| Telegram Media Downloader (Merged) | 1.2.2 | [安装](https://raw.githubusercontent.com/lytree/script/main/browser/telegram-media-downloader-merged.user.js) | 受限频道媒体下载，WebA / WebK 双端，任务面板（取消 / 重试 / 续传）、批量与整组下载、五语 i18n；**只装这一个** |
| GitHub Plus (GitHub 增强) | 0.7.3 | [安装](https://raw.githubusercontent.com/lytree/script/main/browser/github-plus.user.js) | Code 菜单加「Open with VSCode Web」；Release 上传者 / 下载量 / 直方图；Catppuccin 文件图标、界面定制、扩展用户 / 仓库信息、跟踪防护。源自 PRO-2684，GPL-3.0，自 v0.7.2 起本仓库自维护 |

- 地址打不开：确认文件名大小写与上表一致；raw 地址区分大小写。
- 不自动更新：在脚本管理器里检查更新；若副本仍指向旧地址（`scripts/browser/` 或 GMScript），用上表地址覆盖安装一次。
- 出现重复按钮 / 面板：同一功能装了多个脚本（如旧版 `telegram-only`），只保留上表这一个。
- 发布约定：文件名 ASCII kebab-case、不带版本号；`@name` + `@namespace` 构成脚本身份，发布后不改；移动 / 改名须同步改 `@updateURL` / `@downloadURL` 并让用户重装。

### 变更记录

只记**影响已安装用户**的变更（下线、改名、迁址）：

| 日期 | 变更 | 对已装用户 |
| --- | --- | --- |
| 2026-12 | 新增自维护 `github-plus.user.js`（v0.7.2 起，源自 PRO-2684/GitHub_Plus，GPL-3.0），不再从上游同步 | 原 GreasyFork 用户需用上表地址重装一次 |
| 2026-11 | 发布源迁到本仓库；脚本目录由 `scripts/browser/` 移到 `browser/`（v1.2.1 / v1.2.2） | 旧地址已失效，用上表地址重装一次 |
| 2026-11 及更早 | 下线 `wps-auto-signin`；`telegram-only` 并入 `merged`；脚本曾移入 `userscripts/` | 卸载旧版并重装对应新地址 |

## 第三方镜像（browser/）

以下上游脚本**不由本仓库发版**，升级与反馈均以上游为准；安装用下列地址，**不要从本地镜像安装**。

| 脚本 | 上游 | 版本 | 安装 |
| --- | --- | --- | --- |
| Github 增强 · 高速下载 | [XIU2/UserScript](https://github.com/XIU2/UserScript) | 2.6.41 | [GreasyFork 412245](https://greasyfork.org/zh-CN/scripts/412245) |
| 知乎美化 | [XIU2/UserScript](https://github.com/XIU2/UserScript) | 1.5.24 | [GreasyFork 412212](https://greasyfork.org/zh-CN/scripts/412212) |
| 知乎增强 | [XIU2/UserScript](https://github.com/XIU2/UserScript) | 2.3.32 | [GreasyFork 419081](https://greasyfork.org/zh-CN/scripts/419081) |
| 抖音下载 | [zhzLuke96/douyin-dl-user-js](https://github.com/zhzLuke96/douyin-dl-user-js) | 1.5.15 | [Release 直链](https://github.com/zhzLuke96/douyin-dl-user-js/releases/latest/download/dy-dl.user.js) |
| 更好的 X（BetterX） | [Iskongkongyo/BetterX](https://github.com/Iskongkongyo/BetterX) | 4.0.0 | [GreasyFork 588748](https://greasyfork.org/zh-CN/scripts/588748) |
| 网盘直链下载助手（FerryLink） | [Wjavan/FerryLink](https://github.com/Wjavan/FerryLink) | 1.7.0 | [GreasyFork 595544](https://greasyfork.org/zh-CN/scripts/595544) |

`browser/` 下各存一份原样只读副本（README / 许可证 / 各脚本注意事项详见 [`browser/README.md`](browser/README.md)，来源锚点与 sha256 见 [`browser/SOURCES.md`](browser/SOURCES.md)）。同步：

```bash
node browser/sync.mjs --check                    # 只比对
pwsh browser/update.ps1 -Apply -Commit [-Push]   # 检查 → 写盘 → 提交
```

云端由 [`browser-sync`](.github/workflows/browser-sync.yml) 每天 09:00 自动同步。`github-plus.user.js` 不在此链路内。

## 命令行工具（src/）

| 工具 | 入口 | 说明 |
| --- | --- | --- |
| Telegram 工具 | [`src/tdl/`](src/tdl/README.md) | TDLib 命令行：聊天 / 成员、删消息、上传、转发、媒体索引与下载 —— 用法见目录内 README |
| Office 文档 | [`src/office/`](src/office/README.md) | OfficeIMO 生成 / 读取 Word、Excel、PPT，无需装 Office —— 用法见目录内 README |
| 小米互联 | [`src/hyperconnect/`](src/hyperconnect/README.md) | 调小米互联原生文件传输通道把文件送到手机 / 平板 —— 用法与[架构](src/hyperconnect/ARCHITECTURE.md)见目录内文档 |
| Windows 环境 | [`install-wsl-kali/windows/`](install-wsl-kali/windows/README.md) | 系统级环境变量、IrfanView / PotPlayer 文件关联；安装走 `winget configure`、须用 pwsh 7 —— 详见目录内 README |
| 其他脚本 | [`src/`](src/) | `search/btsou`（磁链搜索）、`Downloader/M3u8Downloader`、`crawler/ModianketangCrawler`、`video/*`（转码 / 切割 / 码率）、`wechat/wechat`（UIA 发送消息）等 |

所有 CLI 均支持 `--help`，共享模块通过 `#:include` 引入、不单独运行。

## 开发约定

1. 新脚本优先用 dotnet file-based app；确实不适合 .NET 时 Python 统一走 `uv`。
2. 单文件为主，超过约 500 行且模块边界清晰时才拆目录，共享代码放 `Modules/`。
3. CLI 支持 `--help`；成功返回 `0`、一般错误 `1`、参数错误 `2`；错误信息走 stderr。
4. 路径用 `Path.Combine`，不硬编码盘符。

## 许可

本仓库主体未单独声明整体许可证。`browser/` 下自维护脚本沿用 [`scripts/LICENSE`](scripts/LICENSE)（MIT），其中 `github-plus.user.js` 沿用上游 GPL-3.0；各上游镜像归各自作者所有（见脚本 header 与 [`browser/README.md`](browser/README.md)）。
