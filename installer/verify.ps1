<#
.SYNOPSIS
核对生成的安装包。
.DESCRIPTION
三个安装包都在、文件名带版本号、文件属性里的版本号和版本号的唯一来源一致、大小处在各自的量级。
给 CI 和发版前的检查用：任何一项不对就停下来并说明原因。先运行 installer\build.ps1。
.EXAMPLE
.\installer\verify.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$output = Join-Path $root 'artifacts\installers'

[xml] $props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'Directory.Build.props 里没有找到 <Version>。' }
$version = $version.Trim()

# 每个包的文件名、大小的下限和上限（MB）、文件属性里的产品名称。量级卡得宽：只拦「带错了包」「内容没打进去」这类错
$expected = @(
    @{ File = "RemotePrint-Server-Setup-Full-$version.exe"; MinMB = 300; MaxMB = 600; Product = 'RemotePrint 服务端' },
    @{ File = "RemotePrint-Server-Setup-$version.exe"; MinMB = 15; MaxMB = 80; Product = 'RemotePrint 服务端' },
    @{ File = "RemotePrint-Client-Setup-$version.exe"; MinMB = 3; MaxMB = 30; Product = 'RemotePrint 客户端' }
)

$problems = New-Object System.Collections.Generic.List[string]
foreach ($item in $expected) {
    $path = Join-Path $output $item.File
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        $problems.Add("没有生成 $($item.File)。")
        continue
    }
    $file = Get-Item -LiteralPath $path
    $info = $file.VersionInfo
    $sizeMB = $file.Length / 1MB
    # 平台坑：Inno Setup 把版本资源里的字符串补齐到固定长度，程序读出来末尾带着空格
    $fileVersion = ([string]$info.FileVersion).Trim()
    $product = ([string]$info.ProductName).Trim()
    '{0}  {1:N1} MB  文件版本 {2}  产品 {3}' -f $file.Name, $sizeMB, $fileVersion, $product
    if (($fileVersion -ne $version) -and ($fileVersion -ne "$version.0")) {
        $problems.Add("$($item.File) 的文件版本是「$fileVersion」，和 Directory.Build.props 里的 $version 不一致。")
    }
    if ($product -ne $item.Product) {
        $problems.Add("$($item.File) 的产品名称是「$product」，应该是「$($item.Product)」。")
    }
    if (($sizeMB -lt $item.MinMB) -or ($sizeMB -gt $item.MaxMB)) {
        $problems.Add(('{0} 的大小是 {1:N1} MB，不在 {2} 到 {3} MB 之间：可能带错了包，或者内容没有打进去。' -f $item.File, $sizeMB, $item.MinMB, $item.MaxMB))
    }
}

if ($problems.Count -gt 0) {
    foreach ($problem in $problems) { Write-Host "问题：$problem" }
    throw ('安装包核对没有通过：' + $problems.Count + ' 处问题。')
}
Write-Host "安装包核对通过（版本 $version，三个包）。"
