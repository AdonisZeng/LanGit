<#
.SYNOPSIS
    发布 LanGit 并生成两个独立安装程序（服务器端 / 客户端）。
.DESCRIPTION
    先 dotnet publish 服务端（Server + Agent）与客户端（Studio），
    再用同一份 installer\LanGit.iss 以 /DMyTarget=server|client 编译两次，产出：
      dist\installer\LanGit-Server-Setup-<版本>.exe
      dist\installer\LanGit-Client-Setup-<版本>.exe
    两个包分别只包含对应组件，程序内更新只下载与自己相关的那一个。
    SHA256SUMS.txt 会写入两行校验值。
.PARAMETER Version
    安装程序版本号，默认 0.4.0。
.PARAMETER SkipPublish
    跳过 dotnet publish，直接使用现有 dist 产物编译安装包。
.PARAMETER SkipInstaller
    只发布 exe，不编译安装包；用于先签名 exe、再重新打包的正式发布流程。
#>
[CmdletBinding()]
param(
    [string]$Version = '0.4.0',
    [switch]$SkipPublish,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$serverDir = Join-Path $root 'dist\LanGit-Server'
$studioDir = Join-Path $root 'dist\LanGit-Studio'

if (-not $SkipPublish) {
    # 清空旧产物，避免上一次发布残留的文件混进安装包。
    foreach ($dir in @($serverDir, $studioDir)) {
        if (Test-Path $dir) {
            Remove-Item $dir -Recurse -Force
        }
    }

    $projects = @(
        @{ Path = 'LanGit.Agent\LanGit.Agent.csproj'; Output = $serverDir },
        @{ Path = 'LanGit.Server\LanGit.Server.csproj'; Output = $serverDir },
        @{ Path = 'LanGit.Studio\LanGit.Studio.csproj'; Output = $studioDir }
    )

    foreach ($project in $projects) {
        Write-Host "发布 $($project.Path) ..."
        dotnet publish (Join-Path $root $project.Path) -c Release -o $project.Output -p:Version=$Version
        if ($LASTEXITCODE -ne 0) {
            throw "发布失败：$($project.Path)"
        }
    }
}

$required = @(
    (Join-Path $serverDir 'LanGit.Server.exe'),
    (Join-Path $serverDir 'LanGit.Agent.exe'),
    (Join-Path $studioDir 'LanGit.Studio.exe')
)
foreach ($file in $required) {
    if (-not (Test-Path $file)) {
        throw "缺少发布产物：$file"
    }
}

if ($SkipInstaller) {
    Write-Host '已跳过安装包编译（-SkipInstaller）。'
    return
}

# Inno Setup 编译器需要 UTF-8 BOM 才能正确识别脚本里的中文；
# 若编辑器把文件保存成了无 BOM，这里补写一次再编译。
$issPath = Join-Path $PSScriptRoot 'LanGit.iss'
$issBytes = [IO.File]::ReadAllBytes($issPath)
$hasBom = $issBytes.Length -ge 3 -and
    $issBytes[0] -eq 0xEF -and $issBytes[1] -eq 0xBB -and $issBytes[2] -eq 0xBF
if (-not $hasBom) {
    $issText = [Text.Encoding]::UTF8.GetString($issBytes)
    [IO.File]::WriteAllText($issPath, $issText, [Text.UTF8Encoding]::new($true))
}

$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) {
    throw '未找到 Inno Setup 6 的 ISCC.exe。请先安装：winget install JRSoftware.InnoSetup'
}

# 两个安装包分别只含服务器端与客户端；文件名由 .iss 里的 MyTarget 决定。
$targets = @(
    @{ Target = 'server'; BaseName = "LanGit-Server-Setup-$Version" },
    @{ Target = 'client'; BaseName = "LanGit-Client-Setup-$Version" }
)
$installerDir = Join-Path $root 'dist\installer'
foreach ($item in $targets) {
    $stale = Join-Path $installerDir ($item.BaseName + '.exe')
    if (Test-Path $stale) {
        Remove-Item $stale -Force
    }

    & $iscc "/DMyAppVersion=$Version" "/DMyTarget=$($item.Target)" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "安装包编译失败（$($item.Target)），ISCC 退出码 $LASTEXITCODE"
    }
}

$setups = foreach ($item in $targets) {
    $path = Join-Path $installerDir ($item.BaseName + '.exe')
    if (-not (Test-Path $path)) {
        throw "ISCC 执行成功，但未找到 $path"
    }

    Get-Item $path
}

$hashFile = Join-Path $installerDir 'SHA256SUMS.txt'
$hashLines = foreach ($setup in $setups) {
    $hash = Get-FileHash $setup.FullName -Algorithm SHA256
    "$($hash.Hash.ToLowerInvariant())  $($setup.Name)"
    Write-Host "安装包：$($setup.FullName)"
    Write-Host "SHA256：$($hash.Hash)"
}

Set-Content -Path $hashFile -Value $hashLines -Encoding ascii
Write-Host "校验文件：$hashFile"
