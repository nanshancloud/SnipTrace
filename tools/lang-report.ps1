# 语言资源齐平报告：以英文为基准，列出每种语言缺失 / 多余的键与覆盖率
# 用法：pwsh -File tools/lang-report.ps1 [-Detailed] [-FailOnMissing]
param(
    [switch]$Detailed,
    [switch]$FailOnMissing
)

$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$langDir = Join-Path $root 'src\SnipTrace\Localization'
if (-not (Test-Path $langDir)) { throw "找不到语言资源目录：$langDir" }

$referenceFile = Join-Path $langDir 'Lang.en-US.xaml'
if (-not (Test-Path $referenceFile)) { throw "找不到基准语言文件：$referenceFile" }

function Get-LanguageKeys([string]$path) {
    $text = Get-Content -LiteralPath $path -Raw -Encoding UTF8
    # XAML 里以「{}」转义的键（例如 {}{0} 截图 …）在解析后才是真正的键名，比较前先去转义
    $matches = [regex]::Matches($text, 'x:Key="([^"]*)"')
    $keys = New-Object System.Collections.Generic.HashSet[string]
    foreach ($m in $matches) {
        $key = $m.Groups[1].Value
        if ($key.StartsWith('{}')) { $key = $key.Substring(2) }
        [void]$keys.Add($key)
    }
    return $keys
}

$reference = Get-LanguageKeys $referenceFile
$files = Get-ChildItem $langDir -Filter 'Lang.*.xaml' | Sort-Object Name

$rows = @()
$hasProblem = $false

foreach ($file in $files) {
    if ($file.FullName -eq $referenceFile) { continue }

    $keys = Get-LanguageKeys $file.FullName
    $missing = @($reference | Where-Object { -not $keys.Contains($_) })
    $extra = @($keys | Where-Object { -not $reference.Contains($_) })
    if ($missing.Count -gt 0 -or $extra.Count -gt 0) { $hasProblem = $true }

    $rows += [pscustomobject]@{
        语言     = $file.BaseName -replace '^Lang\.', ''
        键数     = $keys.Count
        缺失     = $missing.Count
        多余     = $extra.Count
        覆盖率   = if ($reference.Count -eq 0) { '100%' } else { '{0:P1}' -f (1 - $missing.Count / $reference.Count) }
    }

    if ($Detailed) {
        foreach ($key in $missing) { Write-Host "  [$($file.BaseName)] 缺：$key" -ForegroundColor DarkYellow }
        foreach ($key in $extra) { Write-Host "  [$($file.BaseName)] 多：$key" -ForegroundColor DarkCyan }
    }
}

Write-Host "基准：Lang.en-US.xaml（$($reference.Count) 键）" -ForegroundColor Cyan
$rows | Format-Table -AutoSize

if ($hasProblem) {
    Write-Host '存在未齐平的语言资源。加 -Detailed 查看具体键名。' -ForegroundColor Yellow
    if ($FailOnMissing) { throw '语言资源未齐平' }
} else {
    Write-Host '全部语言键值与基准一致。' -ForegroundColor Green
}
