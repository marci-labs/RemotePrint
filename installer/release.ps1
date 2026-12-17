<#
.SYNOPSIS
发版前的核对和整理：标签和版本号一致、CHANGELOG 里有这个版本的段落；生成校验和文件和发布说明。
.DESCRIPTION
标签去掉开头的 v 之后必须和 Directory.Build.props 里的版本号一致；CHANGELOG.md 里必须已经有这个版本的段落
（发版记账的改动已经合并）。两者都满足时，在 -OutDir 下写两个文件：
SHA256SUMS.txt（-Installers 下每个安装包的 SHA-256）和 release-notes.md（安装包怎么选、安装文档在哪，然后是 CHANGELOG 里该版本的内容）。
.PARAMETER Tag
Git 标签名，例如 v0.1.0。
.PARAMETER Installers
装着安装包的目录。
.PARAMETER OutDir
校验和文件和发布说明的输出目录，不存在时创建。
.EXAMPLE
.\installer\release.ps1 -Tag v0.1.0 -Installers artifacts\installers -OutDir artifacts\release
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Tag,
    [Parameter(Mandatory = $true)] [string] $Installers,
    [Parameter(Mandatory = $true)] [string] $OutDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# 版本的唯一来源
[xml] $props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'Directory.Build.props 里没有找到 <Version>。' }
$version = $version.Trim()
if ($Tag.TrimStart('v') -ne $version) { throw "标签 $Tag 和 Directory.Build.props 里的版本 $version 不一致。" }

# 只认这个版本的段落；「未发布」段落不算
$lines = @(Get-Content (Join-Path $root 'CHANGELOG.md') -Encoding UTF8)
$heading = '^## \[' + [regex]::Escape($version) + '\]'
$start = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match $heading) { $start = $i; break }
}
if ($start -lt 0) { throw "CHANGELOG.md 里没有 [$version] 的段落：先合并发版记账的改动。" }
$end = $lines.Count
for ($i = $start + 1; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^## \[') { $end = $i; break }
}
$section = @()
if ($end -gt $start + 1) { $section = @($lines[($start + 1)..($end - 1)] | Where-Object { $_.Trim() }) }

# 只收这个版本的三个安装包，目录里留着别的版本的包也不带上
$packages = @(@("RemotePrint-Client-Setup-$version.exe", "RemotePrint-Server-Setup-$version.exe", "RemotePrint-Server-Setup-Full-$version.exe") | ForEach-Object {
    $path = Join-Path $Installers $_
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "$Installers 里没有 $_：先运行 installer\build.ps1。" }
    Get-Item -LiteralPath $path
})
$checksums = @($packages | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
})

$notes = New-Object System.Collections.Generic.List[string]
$notes.Add("# RemotePrint $version")
$notes.Add('')
$notes.Add('安装包三个，`SHA256SUMS.txt` 是它们的 SHA-256 校验和：')
$notes.Add('')
$notes.Add("- ``RemotePrint-Server-Setup-Full-$version.exe``：服务端，第一次安装用它。内含 LibreOffice，会装到还没有 LibreOffice 的电脑上。")
$notes.Add("- ``RemotePrint-Server-Setup-$version.exe``：服务端升级包，不带 LibreOffice，给已经装有 LibreOffice 的电脑升级用。")
$notes.Add("- ``RemotePrint-Client-Setup-$version.exe``：客户端，装在连着打印机的那台电脑上。")
$notes.Add('')
$notes.Add("安装和部署步骤见 [部署文档](https://github.com/marci-labs/RemotePrint/blob/$Tag/docs/DEPLOYMENT.md)。")
$notes.Add('')
$notes.Add('## 更新内容')
foreach ($line in $section) { $notes.Add($line) }

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
# 不带字节顺序标记的 UTF-8：发布说明的第一个字符必须是标题的井号
$utf8 = New-Object Text.UTF8Encoding($false)
# LF 换行：Linux 上的 sha256sum -c 遇到回车符会找不到文件
[IO.File]::WriteAllText((Join-Path (Resolve-Path $OutDir).Path 'SHA256SUMS.txt'), (($checksums -join "`n") + "`n"), [Text.Encoding]::ASCII)
[IO.File]::WriteAllLines((Join-Path (Resolve-Path $OutDir).Path 'release-notes.md'), [string[]]$notes, $utf8)
$checksums | ForEach-Object { $_ }
'release notes: {0} lines -> {1}' -f $notes.Count, (Join-Path $OutDir 'release-notes.md')
