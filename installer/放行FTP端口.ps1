# 班级公布栏 · FTP 端口入站放行（需以管理员身份运行）
# 规则：TCP 2121（控制端口）、TCP 50000-50100（被动模式数据端口）
# 幂等：同名规则先删后建，可重复运行。

$ErrorActionPreference = 'Stop'
$log = Join-Path $PSScriptRoot '..\_diag\firewall-result.txt'
$lines = @()
$lines += 'RUN_AT=' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
$lines += 'IS_ADMIN=' + ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

$rules = @(
    @{ Name = 'ClassBulletin FTP Control (TCP 2121)';      Port = '2121' },
    @{ Name = 'ClassBulletin FTP Passive (TCP 50000-50100)'; Port = '50000-50100' }
)

foreach ($r in $rules) {
    try {
        Get-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
        New-NetFirewallRule -DisplayName $r.Name -Direction Inbound -Protocol TCP -LocalPort $r.Port -Action Allow -Profile Any -ErrorAction Stop | Out-Null
        $lines += 'OK=' + $r.Name + ' PORT=' + $r.Port
    } catch {
        $lines += 'FAILED=' + $r.Name + ' MSG=' + $_.Exception.Message
    }
}

$lines += '--- VERIFY ---'
Get-NetFirewallRule -DisplayName 'ClassBulletin FTP*' -ErrorAction SilentlyContinue |
    ForEach-Object { $lines += ('RULE=' + $_.DisplayName + ' ENABLED=' + $_.Enabled + ' ACTION=' + $_.Action + ' DIRECTION=' + $_.Direction) }
$portFilters = Get-NetFirewallPortFilter -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -eq '2121' -or $_.LocalPort -eq '50000-50100' }
foreach ($p in $portFilters) { $lines += ('PORTFILTER=' + $p.LocalPort + ' PROTOCOL=' + $p.Protocol) }

$dir = Split-Path $log -Parent
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$lines | Set-Content -Path $log -Encoding UTF8
$lines | Write-Output
