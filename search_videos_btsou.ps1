#!/usr/bin/env pwsh
# ============================================================================
# search_videos_btsou.ps1
# 扫描指定目录下视频文件的"番号",逐个调用 btsou.cs 搜索对应磁力链接。
#
# 用法:
#   pwsh search_videos_btsou.ps1 [-Dir <目录>] [-OutDir <输出目录>] [-Pages N] [-Timeout 秒] [-Precise] [-Recurse] [-VideoOnly]
#
# 说明:
#   * 番号正则: (FC2-PPV-\d+|FC2-\d+|[A-Z]{2,5}-\d+)
#   * PPV-<数字> 自动规范化为 FC2-PPV-<数字>
#   * 无番号的文件(如播放器)自动跳过
#   * 每个番号 -> <OutDir>/<番号>.txt (纯磁链,stdout 直出)
#   * 汇总     -> <OutDir>/all_magnets.txt
#   * 统计     -> <OutDir>/summary.txt  (番号,条数)
#   * -Precise 仅保留标题含番号的结果(大幅降噪);默认不过滤以保召回
#   * -Recurse   递归扫描子目录(默认仅当前层)
#   * -VideoOnly 仅扫描视频扩展名(递归时建议开启,避免图片番号噪音)
# ============================================================================

param(
    [string]$Dir      = $(if ($env:VIDEO_SEARCH_DIR) { $env:VIDEO_SEARCH_DIR } else { "." }),
    [string]$OutDir   = (Join-Path $PSScriptRoot "btsou_results"),
    [int]   $Pages    = 1,
    [int]   $Timeout  = 20,
    [switch]$Precise,
    [switch]$Recurse,
    [switch]$VideoOnly
)

$repo  = $PSScriptRoot
$btsou = Join-Path $repo "src\search\btsou.cs"

Set-Location $repo

$pattern  = '(FC2-PPV-\d+|FC2-\d+|[A-Z]{2,5}-\d+)'
$videoExt = @('.mp4', '.mkv', '.avi', '.wmv', '.mov', '.ts', '.m2ts', '.flv', '.rmvb', '.iso')

# ---- 提取不重复番号 ----
$codes = @{}
$files = Get-ChildItem -LiteralPath $Dir -File -Recurse:$Recurse -ErrorAction SilentlyContinue
if ($VideoOnly) {
    # 无扩展名的文件也视为视频(部分下载工具会去掉后缀)
    $files = $files | Where-Object {
        $_.Extension -eq '' -or $videoExt -contains $_.Extension.ToLowerInvariant()
    }
}
foreach ($f in $files) {
    if ($f.Name -match $pattern) {
        $code = $Matches[1].ToUpperInvariant()
        if ($code -match '^PPV-(\d+)$') { $code = "FC2-PPV-$($Matches[1])" }
        $codes[$code] = $true
    }
}
$codeList = $codes.Keys | Sort-Object

if ($codeList.Count -eq 0) {
    Write-Host "未在目录中找到任何番号: $Dir"
    exit 0
}
Write-Host "发现 $($codeList.Count) 个番号: $($codeList -join ', ')"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$allMag = Join-Path $OutDir 'all_magnets.txt'
"" | Set-Content -Encoding utf8 $allMag

$summaryLines = @()
foreach ($code in $codeList) {
    Write-Host "=== 搜索 $code ==="
    $txt = Join-Path $OutDir "$code.txt"
    # 用 splatting 拼参数,避免空字符串参数导致 dotnet run 解析失败
    $appArgs = @('search', $code, '--magnet', '--pages', $Pages, '--timeout', $Timeout)
    if ($Precise) { $appArgs += '--precise' }
    # 磁链走 stdout;进度/日志走 stderr(此处丢弃)
    dotnet run $btsou -- @appArgs > $txt 2>$null
    $mags = (Get-Content -Path $txt -Encoding utf8 | Where-Object { $_ -like 'magnet:*' })
    $n = $mags.Count
    Add-Content -Encoding utf8 $allMag "`n# $code  ($n 条)"
    Add-Content -Encoding utf8 $allMag $mags
    $summaryLines += "$code,$n"
    Write-Host "$code -> $n 条磁链"
}

$summaryLines | Set-Content -Encoding utf8 (Join-Path $OutDir 'summary.txt')
Write-Host "完成。结果目录: $OutDir"
