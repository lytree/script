# browser/ —— 上游脚本的本地只读镜像

[`README.md`](../README.md) 的「关联脚本（上游，非本仓库维护）」一节列出的第三方脚本，在这里各存一份**原样副本**。

存在的原因很简单：上游随时可能删仓库、改名、被墙，而 README 里那些说明（版本号、`@namespace`、`@updateURL` 指向哪里）需要有据可查。有了副本，这些判断可以随时本地复核，而不是靠记忆。

## 这不是安装源

- **不要**从本目录安装脚本，也不要把它当 `@updateURL` 用。安装地址见仓库根目录 `README.md`，升级由上游推送。
- **不要**在这里改代码。镜像一旦本地修改，下次 `sync` 就会被覆盖，而且你会在"这脚本到底是谁的行为"上彻底失去判断。
- 本目录**不随本仓库的 MIT 许可证发布**，各文件仍归各自作者，许可证见下表与文件内 header。

## 清单

| 本地文件 | 脚本 | 上游仓库 | 版本 | 许可证 |
| --- | --- | --- | --- | --- |
| [`github-enhanced.user.js`](github-enhanced.user.js) | Github 增强 · 高速下载 | [XIU2/UserScript](https://github.com/XIU2/UserScript) | 2.6.41 | GPL-3.0 |
| [`zhihu-beautification.user.js`](zhihu-beautification.user.js) | 知乎美化 | [XIU2/UserScript](https://github.com/XIU2/UserScript) | 1.5.24 | GPL-3.0 |
| [`zhihu-enhanced.user.js`](zhihu-enhanced.user.js) | 知乎增强 | [XIU2/UserScript](https://github.com/XIU2/UserScript) | 2.3.32 | GPL-3.0 |
| [`ferrylink.user.js`](ferrylink.user.js) | 网盘直链下载助手（FerryLink） | [Wjavan/FerryLink](https://github.com/Wjavan/FerryLink) | 1.7.0 | GPL-3.0 |
| [`douyin-dl.user.js`](douyin-dl.user.js) | 抖音下载 | [zhzLuke96/douyin-dl-user-js](https://github.com/zhzLuke96/douyin-dl-user-js) | 1.5.15 | MIT |
| [`betterx.user.js`](betterx.user.js) | 更好的 X（BetterX） | [Iskongkongyo/BetterX](https://github.com/Iskongkongyo/BetterX) | 4.0.0 | MIT |

完整来源（原始文件名、下载地址、备用镜像、大小、sha256）在 [`manifest.json`](manifest.json)。本地文件名统一用 ASCII，是因为上游有的名字带中文（`网盘直链下载助手.user.js`）或带版本号（`BetterX-v4.0.0.js`），直接沿用会让每次升级都多一个文件。

> 本目录另有三个**自维护发布源**，不在上表、也不在 `manifest.json`：`get-microsoft-rewards.user.js`、`telegram-media-downloader-merged.user.js`、`github-plus.user.js`（源自 PRO-2684/GitHub_Plus，自 v0.7.2 起改由本仓库维护，GPL-3.0）。它们不走同步，安装与版本说明见根目录 [`README.md`](../README.md) 的「油猴脚本」一节。

## 同步

```bash
# 下载并更新镜像 + manifest（sha256 / 大小 / 日期会一并刷新）
node browser/sync.mjs

# 只比对，不写盘；有差异退出码为 1，适合放进 CI 做版本巡检
node browser/sync.mjs --check

# 只同步指定的几个
node browser/sync.mjs --only=betterx --only=douyin-dl
```

纯 Node 18+，无第三方依赖。下载顺序是 `url` → `alternates`，网络错误会重试一次（HTTP 4xx 是确定性失败，不重试）：Release 资产的真实域名是 `objects.githubusercontent.com`，部分网络直连不通，所以清单里给了 `gh-proxy.com` 镜像；raw 偶尔抽风时退回 Bitbucket / jsDelivr。镜像可能比主干慢一拍，所以**判断版本一律以 sha256 与 `@version` 为准，不以镜像的 lag 为准**。

**信任模型**：首次同步时记下的 `sha256` 是后续比对的锚点。上游正常发版时哈希必然变化，`--check` 会如实报「有更新」；如果版本号没动而哈希变了，那值得停下来看一眼 —— 那意味着对方重写了同版本的文件。判「本地是否已是最新」比的是归一化换行后的内容 —— 本机 `core.autocrlf=true` 会把镜像 checkout 成 CRLF，直接比哈希会永远报有更新。

## 自动更新

`sync.mjs` 只负责把文件拉下来，不认识 git；`update.ps1` 负责「什么时候拉、拉完怎么记账」，检查与写盘调的是同一个 `sync.mjs`，所以手工跑和定时跑不会产生两套行为。

```powershell
.\browser\update.ps1                                  # 只检查（默认），有更新退出码 1
.\browser\update.ps1 -Apply                           # 拉取并写入镜像 + manifest + SOURCES.md
.\browser\update.ps1 -Apply -Commit                   # 写盘后自动提交
.\browser\update.ps1 -Apply -Commit -Push             # 提交并推送
.\browser\update.ps1 -Apply -Only ferrylink,betterx   # 只同步其中几个（manifest 里的 id）
```

默认只查不写：「上游发了新版」和「我决定跟进」是两件事 —— 前者随时发生，后者要顺手校准根目录 `README.md` 里那些取决于实现的判断。`-Commit` 只 stage 受管文件（6 个镜像 + `manifest.json` + `SOURCES.md`），`browser/` 下的其它改动不会被卷进同步提交。上游没动静时加 `-Commit` 也有用：它会收掉上一次中途中断留下的未提交结果。

Windows 上可以让它自己跑：

```powershell
.\browser\update.ps1 -RegisterTask                                       # 每周一 09:00，只提交不推送
.\browser\update.ps1 -RegisterTask -Push -TaskDay Friday -TaskAt 20:00   # 连推送一起做
Unregister-ScheduledTask -TaskName lytree-script-browser-sync -Confirm:$false
```

计划任务以当前用户身份、仅在登录状态下运行；推送是外部动作，只有注册时带上 `-Push` 才会写进任务命令行。三个自维护脚本（`get-microsoft-rewards` / `telegram-media-downloader-merged` / `github-plus`）是发布源，由本仓库自己升版本，不在这条自动更新的链路上（`github-plus` 虽源自上游 PRO-2684/GitHub_Plus，但已改为自维护，不登记在 `manifest.json`）。

不想为它开着机器，就把同一套流程交给 GitHub Actions（[`.github/workflows/browser-sync.yml`](../.github/workflows/browser-sync.yml)）：

- 每天 01:00 UTC（09:00 CST）跑一次 `update.ps1 -Apply -Commit -Push`；上游没动静时不产生提交，job 直接成功退出，所以通知只在真出事（下载失败、push 被拒）时才来。
- 手动触发：Actions → `browser-sync` → Run workflow，`only` 填 `ferrylink,betterx` 之类可以只同步几个。
- 提交身份是 `github-actions[bot]`，用仓库自带的 `GITHUB_TOKEN`（工作流里已声明 `contents: write`）。
- 定时任务（`schedule`）只在默认分支上生效；仓库连续 60 天没有活动时 GitHub 会自动停用它，手动跑一次就会重新启用。

## 来源记录

`@version` 只说明「第几版」，说明不了「对应上游哪一次改动」。所以每个条目除了版本，还记了 commit：

[`SOURCES.md`](SOURCES.md)（每次同步自动重写，别手工改）给出人能读的对照表：

```
node browser/sync.mjs --report    # 同一张表打到 stdout
```

`manifest.json` 里每条记录的 `source` 字段是机器可读的那份：

| 字段 | 含义 |
| --- | --- |
| `refType` / `ref` | 取自分支（`master` / `main`，会移动）还是某个 Release tag（不会变） |
| `commit` | 该文件在上游当前对应的提交 sha —— 后期 diff、bisect、看「某行为哪来的」全靠它 |
| `committedAt` | 该提交的日期 |
| `resolvedUrl` | **实际**命中的下载地址（可能是备用镜像），出问题时先看这里 |
| `fetchedAt` | 该文件内容最后一次与上游对齐的时间 |

## 后期更新的标准动作

1. `node browser/sync.mjs --check` —— 看谁动了。版本号变了会显示 `旧 → 新`；文件没变但上游有新提交会标「上游有新提交，本文件未变」，那可忽略。
2. `node browser/sync.mjs` —— 真正拉取，`manifest.json` 与 `SOURCES.md` 一起刷新。
3. 回头校准仓库根目录 `README.md`：版本号、以及那些「取决于实现」的判断（`@namespace` 是啥、`@updateURL` 指向哪、有没有外部依赖、权限面多大）。这些会随上游重写而失效，镜像就是用来复核它们的。

## 更新镜像的节奏

不追版本。只在两种情况跑一次：

1. 仓库根目录 `README.md` 的关联脚本表需要更新时（顺手把版本号和判断依据一起校准）；
2. 想复核某个脚本的实际行为时（比如确认它到底往哪儿发请求、`@updateURL` 指向哪）。
