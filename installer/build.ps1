<#
.SYNOPSIS
    发布 LanGit 并生成可选择组件的安装程序。
.DESCRIPTION
    先 dotnet publish 服务端（Server + Agent）与客户端（Studio），
    再调用 Inno Setup 的 ISCC.exe 生成 dist\installer\LanGit-Setup-<版本>.exe。
.PARAMETER Version
    安装程序版本号，默认 0.1.0。
.PARAMETER SkipPublish
    跳过 dotnet publish，直接使用现有 dist 产物编译安装包。
.PARAMETER SkipInstaller
    只发布 exe，不编译安装包；用于先签名 exe、再重新打包的正式发布流程。
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.0',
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

& $iscc "/DMyAppVersion=$Version" $issPath
if ($LASTEXITCODE -ne 0) {
    throw "安装包编译失败，ISCC 退出码 $LASTEXITCODE"
}

$setup = Get-ChildItem (Join-Path $root 'dist\installer\LanGit-Setup-*.exe') |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
if (-not $setup) {
    throw 'ISCC 执行成功，但未找到 dist\installer\LanGit-Setup-*.exe'
}

$hash = Get-FileHash $setup.FullName -Algorithm SHA256
$hashFile = Join-Path $setup.DirectoryName 'SHA256SUMS.txt'
$hashLine = "$($hash.Hash.ToLowerInvariant())  $($setup.Name)"
Set-Content -Path $hashFile -Value $hashLine -Encoding ascii
Write-Host "安装包：$($setup.FullName)"
Write-Host "SHA256：$($hash.Hash)"
Write-Host "校验文件：$hashFile"
