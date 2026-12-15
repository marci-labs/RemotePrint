<#
.SYNOPSIS
生成 RemotePrint 的两个 Windows 安装包。
.DESCRIPTION
发布服务端和客户端，确认 LibreOffice 的官方安装包在本地齐全可用，然后用 Inno Setup 7 编译两个安装脚本。
产物在仓库根目录的 artifacts\installers 下。
.PARAMETER Configuration
发布用的配置，默认 Release。
.PARAMETER IsccPath
Inno Setup 的编译器：ISCC.exe 的路径，或者它所在的目录。不给时依次找环境变量 INNO_SETUP_DIR 和几个标准的安装位置。
.PARAMETER LibreOfficeMsi
现成的 LibreOffice 官方安装包（x64）。不给时用 %LOCALAPPDATA%\RemotePrint\tools\download 下的缓存，没有就从官方站点下载。
.PARAMETER SkipPublish
跳过 dotnet publish，直接用 artifacts\installer-stage 里已有的发布结果（只改安装脚本时省时间）。
.EXAMPLE
.\installer\build.ps1
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $IsccPath = $env:INNO_SETUP_DIR,
    [string] $LibreOfficeMsi = '',
    [switch] $SkipPublish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# 和 docs\DEPLOYMENT.md 里「验证过的版本」保持一致
$LibreOfficeVersion = '26.8.3'
$LibreOfficeFile = "LibreOffice_$LibreOfficeVersion`_Win_x86-64.msi"
$LibreOfficeUrl = "https://download.documentfoundation.org/libreoffice/stable/$LibreOfficeVersion/win/x86_64/$LibreOfficeFile"
# 官方站点上 .sha256 文件里的值；升级 LibreOffice 时一起换
$LibreOfficeSha256 = '0e6918c273eabbdbbd800ee0dacbbf130a14c13c2e4cec861b06dd59e015bf94'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifacts = Join-Path $root 'artifacts'
$stage = Join-Path $artifacts 'installer-stage'
$output = Join-Path $artifacts 'installers'

function Get-Version {
    # 版本的唯一来源
    [xml] $props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
    $version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
    if (-not $version) { throw 'Directory.Build.props 里没有找到 <Version>。' }
    return $version.Trim()
}

function Publish-App([string] $Project, [string] $Destination) {
    Write-Host "发布 $Project 到 $Destination"
    & dotnet publish (Join-Path $root $Project) "-p:PublishProfile=win-x64" "-c" $Configuration "-o" $Destination --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $Project 失败（退出码 $LASTEXITCODE）。" }
}

function Get-LibreOfficeMsi([string] $Path) {
    if (-not $Path) {
        $Path = Join-Path $env:LOCALAPPDATA "RemotePrint\tools\download\$LibreOfficeFile"
    }
    if (-not (Test-Path $Path)) {
        if (-not (Test-Path (Split-Path $Path))) { New-Item -ItemType Directory -Path (Split-Path $Path) | Out-Null }
        Write-Host "下载 LibreOffice 的官方安装包（约 376 MB）到 $Path"
        $part = "$Path.part"
        Invoke-WebRequest -Uri $LibreOfficeUrl -OutFile $part -UseBasicParsing
        Move-Item $part $Path -Force
    }
    $hash = (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $LibreOfficeSha256) {
        throw "$Path 的 SHA-256 是 $hash，和固定值 $LibreOfficeSha256 不一致。删掉它重新运行，或者用 -LibreOfficeMsi 指定另一份。"
    }
    return (Resolve-Path $Path).Path
}

function Find-Compiler([string] $Path) {
    $candidates = @()
    if ($Path) {
        $candidates += $Path
        $candidates += (Join-Path $Path 'ISCC.exe')
    }
    $candidates += @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe')
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate -PathType Leaf)) { return (Resolve-Path $candidate).Path }
    }
    throw @'
找不到 Inno Setup 7 的编译器。装法任选一种，然后重新运行：
  winget install --id JRSoftware.InnoSetup.7 -e --silent
  或者到 https://jrsoftware.org/isdl.php 下载安装。
也可以用 -IsccPath 指出 ISCC.exe 的位置。
'@
}

$version = Get-Version
$compiler = Find-Compiler $IsccPath
$msi = Get-LibreOfficeMsi $LibreOfficeMsi
Write-Host "版本 $version，编译器 $compiler"

if (-not $SkipPublish) {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    Publish-App 'src\RemotePrint.Server' (Join-Path $stage 'server')
    Publish-App 'src\RemotePrint.Client' (Join-Path $stage 'client')
}
foreach ($app in 'server', 'client') {
    if (-not (Test-Path (Join-Path $stage $app))) { throw "$stage\$app 里没有发布结果。去掉 -SkipPublish 重新运行。" }
}
New-Item -ItemType Directory -Path $output -Force | Out-Null

foreach ($script in 'RemotePrint.Server.iss', 'RemotePrint.Client.iss') {
    $app = if ($script -like 'RemotePrint.Server*') { 'server' } else { 'client' }
    Write-Host "编译 $script"
    & $compiler /Q "/DMyAppVersion=$version" "/DPublishDir=$(Join-Path $stage $app)" "/DLibreOfficeVersion=$LibreOfficeVersion" `
        "/DLibreOfficeMsiName=$LibreOfficeFile" "/DLibreOfficeMsi=$msi" (Join-Path $PSScriptRoot $script)
    if ($LASTEXITCODE -ne 0) { throw "编译 $script 失败（退出码 $LASTEXITCODE）。" }
}

Write-Host ''
Get-ChildItem $output -Filter "*-Setup-$version.exe" | ForEach-Object {
    '{0}  {1:N1} MB' -f $_.Name, ($_.Length / 1MB)
}
