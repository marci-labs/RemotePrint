<#
.SYNOPSIS
生成 RemotePrint 的三个 Windows 安装包。
.DESCRIPTION
发布服务端和客户端，然后用 Inno Setup 7 编译安装脚本：客户端一个，服务端两个（完整包带着 LibreOffice，升级包不带）。
编完整包之前会确认 LibreOffice 的官方安装包在本地齐全可用。产物在仓库根目录的 artifacts\installers 下。
.PARAMETER Configuration
发布用的配置，默认 Release。
.PARAMETER IsccPath
Inno Setup 的编译器：ISCC.exe 的路径，或者它所在的目录。不给时依次找环境变量 INNO_SETUP_DIR 和几个标准的安装位置。
.PARAMETER LibreOfficeMsi
现成的 LibreOffice 官方安装包（x64）。不给时用 %LOCALAPPDATA%\RemotePrint\tools\download 下的缓存，没有就从官方站点下载。
.PARAMETER SkipFull
不生成服务端的完整包，只生成客户端和服务端的升级包。这时不需要 LibreOffice 的官方安装包。
.PARAMETER SkipPublish
跳过 dotnet publish，直接用 artifacts\installer-stage 里已有的发布结果（只改安装脚本时省时间）。发布目录里必须是同一个版本的程序，否则构建会停下来。
.EXAMPLE
.\installer\build.ps1
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $IsccPath = $env:INNO_SETUP_DIR,
    [string] $LibreOfficeMsi = '',
    [switch] $SkipFull,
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
# 只有完整包里带着 LibreOffice 的官方安装包；不编完整包就不用准备它
$msi = ''
if (-not $SkipFull) { $msi = Get-LibreOfficeMsi $LibreOfficeMsi }
Write-Host "版本 $version，编译器 $compiler"

if (-not $SkipPublish) {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    Publish-App 'src\RemotePrint.Server' (Join-Path $stage 'server')
    Publish-App 'src\RemotePrint.Client' (Join-Path $stage 'client')
}
foreach ($app in 'server', 'client') {
    if (-not (Test-Path (Join-Path $stage $app))) { throw "$stage\$app 里没有发布结果。去掉 -SkipPublish 重新运行。" }
}
if ($SkipPublish) {
    # 跳过发布时，发布目录里可能是别的版本留下的程序：装进安装包就会名不副实，所以先核对文件版本
    $stagedPrograms = @{ server = 'RemotePrint.Server.exe'; client = 'RemotePrint.Client.exe' }
    foreach ($staged in $stagedPrograms.GetEnumerator()) {
        $published = Join-Path (Join-Path $stage $staged.Key) $staged.Value
        $fileVersion = ''
        if (Test-Path -LiteralPath $published) { $fileVersion = (Get-Item -LiteralPath $published).VersionInfo.FileVersion }
        if (($fileVersion -ne $version) -and (-not $fileVersion.StartsWith("$version."))) {
            throw "$published 的文件版本是「$fileVersion」，和 Directory.Build.props 里的 $version 不一致。去掉 -SkipPublish 重新运行。"
        }
    }
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
# 上一次为同一个版本生成的安装包先清掉，免得目录里留下和这次参数不符的旧文件
Get-ChildItem $output -Filter "*-Setup*$version.exe" | Remove-Item -Force

function Invoke-Compiler([string] $Script, [string] $App, [string[]] $Defines) {
    Write-Host "编译 $Script"
    $arguments = @("/DMyAppVersion=$version", "/DPublishDir=$(Join-Path $stage $App)") + $Defines
    & $compiler /Q @arguments (Join-Path $PSScriptRoot $Script)
    if ($LASTEXITCODE -ne 0) { throw "编译 $Script 失败（退出码 $LASTEXITCODE）。" }
}

$serverDefines = @("/DLibreOfficeVersion=$LibreOfficeVersion")
Invoke-Compiler 'RemotePrint.Client.iss' 'client' @()
Invoke-Compiler 'RemotePrint.Server.iss' 'server' $serverDefines
if (-not $SkipFull) {
    $fullDefines = $serverDefines + @("/DFullPackage=1", "/DLibreOfficeMsiName=$LibreOfficeFile", "/DLibreOfficeMsi=$msi")
    Invoke-Compiler 'RemotePrint.Server.iss' 'server' $fullDefines
}

Write-Host ''
Get-ChildItem $output -Filter "*-Setup*$version.exe" | Sort-Object Name | ForEach-Object {
    '{0}  {1:N1} MB' -f $_.Name, ($_.Length / 1MB)
}
