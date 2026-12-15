<#
.SYNOPSIS
把刚生成的服务端升级包在这台电脑上静默装一次，核对只有真装才看得出来的东西。
.DESCRIPTION
给 CI 的 Windows 运行器用（管理员权限、用完即弃的机器），先运行 installer\build.ps1。依次做三件事：
装上服务端升级包；在它上面再装一次；卸载。每一步都核对结果，任何一项不对就停下来，说明是哪一项，
并把安装日志里和服务、防火墙、出错有关的行打印出来。
只装升级包，不装完整包：服务端两个包的安装脚本是同一份，区别只在带不带 LibreOffice。
运行器上一般没有 LibreOffice，第一次安装的退出码是 11（装好了，只能处理 PDF）；有的话是 0，两种都算对。
.EXAMPLE
.\installer\smoke.ps1
#>
[CmdletBinding()]
param(
    [int]$Port = 53980
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$serviceName = 'RemotePrint.Server'
$ruleName = 'RemotePrint'
$programDir = Join-Path $env:ProgramFiles 'RemotePrint\Server'
$programExe = Join-Path $programDir 'RemotePrint.Server.exe'
$dataDir = Join-Path $env:ProgramData 'RemotePrint'
$work = Join-Path ([IO.Path]::GetTempPath()) ('RemotePrint-smoke-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work | Out-Null
$script:step = 0

function Get-ServerService { Get-CimInstance Win32_Service -Filter "Name='$serviceName'" }
# 入站规则的条数；防火墙枚举不了时是 -1，这时对规则的核对跳过，不冒充「没有规则」
function Get-RuleCount {
    try { return @(Get-NetFirewallRule -ErrorAction Stop | Where-Object { $_.Name -eq $ruleName -or $_.DisplayName -eq $ruleName }).Count }
    catch { return -1 }
}
function Get-ApiCode {
    try {
        # 不走系统代理：本机回环地址经代理会连不上
        $request = [Net.HttpWebRequest]::Create('http://127.0.0.1:' + $Port + '/api/devices')
        $request.Proxy = $null
        $request.Timeout = 5000
        $response = $request.GetResponse()
        try { return [int]$response.StatusCode } finally { $response.Close() }
    }
    catch { return 0 }
}
function Wait-Until([scriptblock]$Condition, [int]$Seconds) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt $Seconds) {
        if (& $Condition) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}
# 运行安装程序或卸载程序，等它返回，记下退出码、用时和它的日志
function Invoke-Setup([string]$File, [string[]]$ExtraArguments) {
    $script:step++
    $log = Join-Path $work ('step-' + $script:step + '.log')
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/LOG="' + $log + '"')) + $ExtraArguments
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $File -ArgumentList $arguments -PassThru -Wait
    return @{ ExitCode = $process.ExitCode; Seconds = [math]::Round($clock.Elapsed.TotalSeconds, 1); Log = $log }
}
function Get-LogLines([string]$Log, [string]$Pattern) {
    if (-not (Test-Path -LiteralPath $Log)) { return @() }
    return @(Get-Content -LiteralPath $Log -Encoding UTF8 | Where-Object { $_ -match $Pattern } | ForEach-Object { $_.Trim() })
}
# 核对一项：不对就把日志里有关的行打印出来，再停下来
function Assert-That([bool]$Condition, [string]$What, [string]$Log) {
    if ($Condition) { Write-Host "通过：$What"; return }
    Write-Host "没有通过：$What"
    foreach ($line in (Get-LogLines $Log '错误|Error|sc\.exe|netsh')) { Write-Host ('  安装日志：' + $line) }
    throw ('真装检查没有通过：' + $What)
}

try {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '需要管理员权限：在提了权的命令行里运行。' }
    if (Get-ServerService) { throw ('这台电脑上已经有服务 ' + $serviceName + '，真装检查要用一台没有装过的机器。') }
    if (Test-Path -LiteralPath $programDir) { throw ('这台电脑上已经有 ' + $programDir + '，真装检查要用一台没有装过的机器。') }

    $root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
    [xml] $props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
    $version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
    if (-not $version) { throw 'Directory.Build.props 里没有找到 <Version>。' }
    $version = $version.Trim()
    $setup = Join-Path $root "artifacts\installers\RemotePrint-Server-Setup-$version.exe"
    if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) { throw ('没有找到 ' + $setup + '：先运行 installer\build.ps1。') }
    $rulesBefore = Get-RuleCount
    if ($rulesBefore -lt 0) { Write-Host '防火墙规则枚举不了：对入站规则的核对跳过。' }

    # 1. 装上
    Write-Host ('第一次安装：' + $setup)
    $first = Invoke-Setup $setup @()
    Write-Host ('  退出码 {0}，用时 {1} 秒' -f $first.ExitCode, $first.Seconds)
    Assert-That (($first.ExitCode -eq 0) -or ($first.ExitCode -eq 11)) ('第一次安装的退出码是 ' + $first.ExitCode + '，应该是 11（这台机器上没有 LibreOffice）或 0（有）') $first.Log
    $running = Wait-Until { $service = Get-ServerService; $service -and $service.State -eq 'Running' } 30
    Assert-That $running ('服务 ' + $serviceName + ' 已注册并在运行') $first.Log
    $service = Get-ServerService
    Assert-That ($service.StartMode -eq 'Auto') ('服务的启动类型是 ' + $service.StartMode + '，应该是 Auto（自动）') $first.Log
    Assert-That ($service.PathName -eq $programExe) ('服务运行的是 ' + $service.PathName) $first.Log
    Assert-That (Wait-Until { (Get-ApiCode) -eq 200 } 30) ('GET http://127.0.0.1:' + $Port + '/api/devices 返回 200') $first.Log
    $create = @(Get-LogLines $first.Log 'sc\.exe create')
    Assert-That (($create.Count -eq 1) -and ($create[0] -match 'binPath= "[^"]+" start= auto$') -and (-not $create[0].Contains('""'))) ('安装日志里注册服务的命令行只有一重引号：' + ($create -join ' | ')) $first.Log
    if ($rulesBefore -ge 0) {
        $rulesAfter = Get-RuleCount
        Assert-That ($rulesAfter -eq ($rulesBefore + 1)) ('安装程序加了一条名为 ' + $ruleName + ' 的入站规则：之前 ' + $rulesBefore + ' 条，现在 ' + $rulesAfter + ' 条') $first.Log
    }

    # 2. 在它上面再装一次：覆盖安装就是升级，服务要先删掉已有的登记再注册
    Write-Host '在它上面再装一次'
    $second = Invoke-Setup $setup @()
    Write-Host ('  退出码 {0}，用时 {1} 秒' -f $second.ExitCode, $second.Seconds)
    Assert-That ($second.ExitCode -eq 0) ('第二次安装的退出码是 ' + $second.ExitCode + '，应该是 0') $second.Log
    $delete = @(Get-LogLines $second.Log 'sc\.exe delete')
    $createAgain = @(Get-LogLines $second.Log 'sc\.exe create')
    Assert-That (($delete.Count -ge 1) -and ($createAgain.Count -ge 1) -and ($delete[0] -lt $createAgain[0])) '第二次安装的日志里先删除已有的服务登记，再注册服务' $second.Log
    Assert-That (Wait-Until { $service = Get-ServerService; $service -and $service.State -eq 'Running' } 30) ('再装一次之后服务 ' + $serviceName + ' 还在运行') $second.Log

    # 3. 卸载。卸载程序先把自己复制到临时目录再运行，启动它的命令返回时卸载还在后台继续：等它自己的程序没了再核对
    $uninstaller = Join-Path $programDir 'unins000.exe'
    Assert-That (Test-Path -LiteralPath $uninstaller) '安装目录里有卸载程序 unins000.exe' $second.Log
    Write-Host '卸载（/DELETEDATA=1）'
    $removed = Invoke-Setup $uninstaller @('/DELETEDATA=1')
    Write-Host ('  退出码 {0}，用时 {1} 秒' -f $removed.ExitCode, $removed.Seconds)
    Assert-That ($removed.ExitCode -eq 0) ('卸载的退出码是 ' + $removed.ExitCode + '，应该是 0') $removed.Log
    Assert-That (Wait-Until { -not (Test-Path -LiteralPath $uninstaller) } 60) '卸载程序自己的 unins000.exe 已经删掉（说明卸载在后台做完了）' $removed.Log
    Assert-That (Wait-Until { -not (Get-ServerService) } 30) ('服务 ' + $serviceName + ' 已经删掉') $removed.Log
    Assert-That (-not (Test-Path -LiteralPath $programDir)) ('程序目录 ' + $programDir + ' 已经删掉') $removed.Log
    Assert-That (-not (Test-Path -LiteralPath $dataDir)) ('加了 /DELETEDATA=1，数据目录 ' + $dataDir + ' 也删掉了') $removed.Log
    if ($rulesBefore -ge 0) {
        Assert-That ((Get-RuleCount) -eq $rulesBefore) ('安装程序加的入站规则已经移除：现在是 ' + (Get-RuleCount) + ' 条，和安装前一样') $removed.Log
    }

    Write-Host "真装检查通过（版本 $version）：装上、再装一次、卸载。"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
