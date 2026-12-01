#!/usr/bin/env pwsh
# ============================================================================
# update.ps1 - browser/ 上游脚本镜像的自动更新：检查 -> 写盘 -> 提交 -> 推送
#
# 用法:
#   .\browser\update.ps1                          # 只检查（默认），有更新退出码 1
#   .\browser\update.ps1 -Apply                   # 拉取并写入镜像 + manifest + SOURCES.md
#   .\browser\update.ps1 -Apply -Commit           # 写盘后自动 git commit
#   .\browser\update.ps1 -Apply -Commit -Push     # 提交并推送
#   .\browser\update.ps1 -Apply -Only ferrylink,betterx   # 只处理指定的几个（manifest 里的 id）
#   .\browser\update.ps1 -RegisterTask            # 注册每周一 09:00 的计划任务
#
# 退出码: 0 无变化或已成功应用 / 1 有更新但未应用、或拉取失败 / 2 参数或环境错误
#
# 与 sync.mjs 的分工:
#   sync.mjs 只做「把上游文件拉下来并记来源」，不认识 git；
#   本脚本管「什么时候拉、拉完怎么记账」。检查与写盘调的是同一个 sync.mjs，
#   所以手工跑和计划任务跑不会产生两套行为。
#
# 只管 6 个上游镜像。browser/ 下另外两个自维护脚本
# （get-microsoft-rewards / telegram-media-downloader-merged）是发布源，
# 由本仓库自己升版本，不在这里更新。
# ============================================================================

[CmdletBinding()]
param(
    # 只处理指定条目（manifest.json 里的 id），可重复传
    [string[]]$Only,

    # 真正写盘；不加则只检查
    [switch]$Apply,

    # 写盘后自动提交（只 stage 受管的那几个文件）
    [switch]$Commit,

    # 提交后推送（隐含 -Commit）
    [switch]$Push,

    # 注册 / 覆盖计划任务（Windows），等价于定期执行 -Apply -Commit -Push
    [switch]$RegisterTask,

    # 计划任务执行时间与时区内的星期
    [string]$TaskAt = '09:00',
    [ValidateSet('Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday')]
    [string]$TaskDay = 'Monday'
)

$ErrorActionPreference = 'Stop'

# node 的 stdout 是 UTF-8。Windows 控制台默认 GBK 时，捕获后再转打会变成乱码，
# 所以统一按 UTF-8 解码。
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$script:ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $PSCommandPath }
$script:SyncPath = Join-Path $script:ScriptDir 'sync.mjs'
$script:ManifestPath = Join-Path $script:ScriptDir 'manifest.json'
$script:TaskName = 'lytree-script-browser-sync'
$script:RepoRoot = $null

function Write-Section {
    param([string]$Text)
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

function Write-Detail {
    param([string]$Text)
    Write-Host "   $Text" -ForegroundColor DarkGray
}

function Write-Good {
    param([string]$Text)
    Write-Host "   $Text" -ForegroundColor Green
}

function Write-Caution {
    param([string]$Text)
    Write-Host "   $Text" -ForegroundColor Yellow
}

function Fail {
    param([string]$Text, [int]$Code = 2)
    Write-Host "   $Text" -ForegroundColor Red
    exit $Code
}

# ---- 仓库根：从脚本所在目录往上找 .git ----
function Find-RepoRoot {
    $dir = $script:ScriptDir
    while ($dir) {
        if (Test-Path -LiteralPath (Join-Path $dir '.git')) { return $dir }
        $parent = Split-Path -Parent $dir
        if (-not $parent -or $parent -eq $dir) { return $null }
        $dir = $parent
    }
    return $null
}

# ---- 调 sync.mjs：输出直接打屏，只把退出码当返回 ----
# -Capture 额外把 stdout 收下来，用于区分「有更新」和「下载失败」——两者退出码都是 1。
function Invoke-Sync {
    param([string[]]$SyncArgs, [switch]$Capture)

    $nodeArgs = @($script:SyncPath) + @($SyncArgs)

    if ($Capture) {
        $lines = & node @nodeArgs
        $code = $LASTEXITCODE
        $lines | ForEach-Object { Write-Host $_ }
        return [pscustomobject]@{ Code = $code; Output = ($lines -join "`n") }
    }

    & node @nodeArgs | Out-Host
    return $LASTEXITCODE
}

# ---- 只提交受管文件 ----
# 不用 `git status -- browser`，否则你在 browser/ 下的其它改动（README、自维护脚本）
# 会被顺手卷进「同步镜像」这个提交里。
function Invoke-ManagedCommit {
    param([switch]$DoPush)

    $latest = Get-Content -LiteralPath $script:ManifestPath -Raw | ConvertFrom-Json
    $managed = @('manifest.json', 'SOURCES.md') + @($latest.scripts | ForEach-Object { $_.file })
    $managedPaths = @($managed | ForEach-Object { "browser/$_" })

    Push-Location $script:RepoRoot
    try {
        $changed = @(git status --porcelain -- $managedPaths | Where-Object { $_ -match '\S' })
        if ($changed.Count -eq 0) {
            Write-Good '受管文件没有未提交的变更。'
            exit 0
        }

        $paths = @($changed | ForEach-Object { $_.Substring(3).Trim('"') })
        $names = @($paths | Where-Object { $_ -like '*.user.js' } | ForEach-Object { Split-Path $_ -Leaf })

        $subject = if ($names.Count -eq 1) { $names[0] } elseif ($names.Count -gt 1) { "$($names.Count) 个脚本" } else { '来源信息' }
        $message = "chore(browser): 同步上游脚本镜像（$subject）"

        git add -- $paths
        if ($LASTEXITCODE -ne 0) { Fail 'git add 失败。' 1 }

        git commit -m $message | Out-Host
        if ($LASTEXITCODE -ne 0) { Fail 'git commit 失败。' 1 }

        Write-Section '已提交'
        foreach ($path in $paths) { Write-Detail $path }

        if (-not $DoPush) {
            Write-Detail '未推送 —— 加 -Push 可一并推上去。'
            exit 0
        }

        Write-Section '推送'
        git push | Out-Host
        if ($LASTEXITCODE -ne 0) {
            # 定时任务和手工提交可能撞车：拉远端 rebase 后重试一次，真冲突就交给人
            Write-Caution 'push 被拒，拉取远端后重试一次…'
            git pull --rebase --autostash | Out-Host
            if ($LASTEXITCODE -eq 0) { git push | Out-Host }
        }
        if ($LASTEXITCODE -ne 0) {
            Write-Caution 'git push 失败（没有 upstream、远端拒绝或 rebase 冲突）。提交已在本地，手工处理即可。'
            exit 1
        }

        Write-Good '已推送。'
        exit 0
    }
    finally {
        Pop-Location
    }
}

# ---- 参数预处理 ----
if ($Push -and -not $Commit) { $Commit = $true }

if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    Fail '未找到 node。需要 Node 18+（sync.mjs 只用内置 fetch，无第三方依赖）。'
}
if (-not (Test-Path -LiteralPath $script:SyncPath)) {
    Fail "缺少 $($script:SyncPath)，无法同步。"
}

$script:RepoRoot = Find-RepoRoot
if (($Commit -or $RegisterTask) -and -not $script:RepoRoot) {
    Fail '当前目录不在 git 仓库内，无法提交或注册计划任务。'
}

# 校验 -Only：提前拦掉拼错的 id，别让它跟「有更新」共用退出码 1
$manifest = Get-Content -LiteralPath $script:ManifestPath -Raw | ConvertFrom-Json
$knownIds = @($manifest.scripts | ForEach-Object { $_.id })
if ($Only) {
    $unknown = @($Only | Where-Object { $knownIds -notcontains $_ })
    if ($unknown.Count -gt 0) {
        Fail "未知的脚本 id：$($unknown -join ', ')。可用：$($knownIds -join ', ')（manifest.json）"
    }
}
$onlyArgs = @()
if ($Only) { $onlyArgs = @($Only | ForEach-Object { "--only=$_" }) }

# ---- 注册计划任务 ----
if ($RegisterTask) {
    if (-not $IsWindows) { Fail '计划任务只支持 Windows；其他平台请用 cron 调本脚本。' }

    $pwshPath = (Get-Process -Id $PID).Path
    # 推送是外部动作，只有注册时显式给了 -Push 才写进任务命令行
    $argLine = '-NoProfile -File "{0}" -Apply -Commit' -f $PSCommandPath
    if ($Push) { $argLine += ' -Push' }
    $action = New-ScheduledTaskAction -Execute $pwshPath -Argument $argLine -WorkingDirectory $script:RepoRoot
    $trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek $TaskDay -At $TaskAt
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries

    Register-ScheduledTask -TaskName $script:TaskName -Action $action -Trigger $trigger `
        -Settings $settings -Description '同步 browser/ 下的上游油猴脚本镜像并提交' -Force | Out-Null

    Write-Section "计划任务已注册：$($script:TaskName)"
    Write-Detail "时间：每周 $TaskDay $TaskAt"
    Write-Detail "命令：$pwshPath $argLine"
    Write-Detail "删除：Unregister-ScheduledTask -TaskName $($script:TaskName) -Confirm:`$false"
    exit 0
}

# ---- 检查 ----
Write-Section '检查上游（sync.mjs --check）'
$check = Invoke-Sync -SyncArgs (@('--check') + $onlyArgs) -Capture
$checkCode = $check.Code

if ($checkCode -eq 2) { Fail 'sync.mjs 参数错误。' }
if ($checkCode -ne 0 -and $checkCode -ne 1) { exit $checkCode }
if ($checkCode -eq 1 -and $check.Output -match '下载失败') {
    Fail '至少一个脚本下载失败（网络受限或上游改了路径），本次不写盘。' 1
}

if ($checkCode -eq 0) {
    Write-Section '结束'
    Write-Good '镜像与上游一致，上游没有新版本。'

    if (-not $Commit) { exit 0 }

    # 上游没动，但本地可能留着上一次没提交的同步结果（中途中断、commit 失败）
    Write-Caution '仍检查有没有遗留未提交的镜像变更…'
    Invoke-ManagedCommit -DoPush:$Push
    exit 0
}

if (-not $Apply) {
    Write-Section '结束'
    Write-Caution '上游有更新，本地未写盘。'
    Write-Detail '写入镜像：.\browser\update.ps1 -Apply'
    Write-Detail '写入并提交：.\browser\update.ps1 -Apply -Commit'
    exit 1
}

# ---- 写盘 ----
Write-Section '写入镜像'
$applyCode = Invoke-Sync $onlyArgs
if ($applyCode -ne 0) { Fail 'sync.mjs 同步失败，镜像可能处于半更新状态，请重跑一次或用 -Only 单独处理。' 1 }

if (-not $Commit) {
    Write-Section '结束'
    Write-Good '镜像已更新。未提交 —— 加 -Commit 可让本脚本代劳。'
    exit 0
}

Invoke-ManagedCommit -DoPush:$Push
