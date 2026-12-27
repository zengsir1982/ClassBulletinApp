<#
.SYNOPSIS
    班级公布栏 · 教室机本机配置写入（班级码认班 / 订阅 / 数据源 / 开机错峰）。

.DESCRIPTION
    只写 settings.json，**绝不碰 users.json**（账号表保留）。

    设计要点：
      1. 合并写，不整体覆盖 —— 现场机器上老师调过的字号、颜色、小窗位置
         都还在 settings.json 里，整体覆盖会把它们清掉。
      2. SelectedClass 与 BoardSyncClassKey 必须同值 —— 前者是「顶栏显示哪个班」，
         后者是「这台机订阅哪个班」，两个不一致就会出现「显示 A、判 A 的作业」。
      3. 认班不依赖机器名清单：给 -Class 就直接写；不给就从同目录 classes.csv
         按班级码 / 菜单序号选一次。机器名只用于第 4 条的错峰，不需要人工维护。
      4. UpdateStartupDelaySeconds 按机器名散列到 30~150 秒 —— 90 台同时开机
         如果同一秒登录 FTP，突发比稳态更容易打爆。
      5. 只改下面「受管字段」这几项，其余一切原样保留。
      6. 先备份、后原子写（tmp → Move），写完回读校验，校验不过就报错退出。
      7. 本轮不写 DeskPin*：贴桌面仍按现有首次询问 / 本机设置处理。
      8. -Modules 可指定安装时启用的内置可选模块（当前可选 grades / board / seat）；不传就不动 EnabledModules，
         沿用安装器复选框或教师在「设置模块 → 模块管理」里的运行时选择；关闭不删成绩 / 黑板数据。

.PARAMETER Modules
    安装时启用的内置可选模块清单（逗号分隔，当前可选 grades=成绩中心 / board=黑板（涂鸦板）/ seat=座位表（考勤 / 点评 / 随机抽人））。
    例如 -Modules "grades,board,seat" 三个都启用；-Modules "grades" 只启用成绩中心（黑板 / 座位表关闭）；
    -Modules "" 或 "-none" 全部关闭（不删除 grades.json、涂鸦板配置与笔迹）。
    不传本参数时完全不碰 EnabledModules。
    本班名称，必须与课表里的班级名**完全一致**（含括号、年级前缀），
    例如 "八年级(22)班"。写错就会出现「显示这个班、课表却是空的」。
    不给本参数时，按 -ClassList 交互选择班级码 / 序号。

.PARAMETER ClassList
    班级清单 CSV，默认脚本同目录 classes.csv。列：Code,Class,Note。
    Class 列必须与课表里的班级名完全一致；Note 只是给人看的备注。

.PARAMETER DataDir
    数据目录，默认读安装包登记 HKCU:\Software\ClassBulletinApp\DataDir；
    没登记时退回 %APPDATA%\ClassBulletinApp。settings.json 会写到这个目录。

.PARAMETER ClassCode
    直接按班级码取班级，便于一条命令部署（例如 deploy.cmd 2201）。

.PARAMETER ListClasses
    只列出班级码表并退出，不写任何文件。

.PARAMETER SettingsPath
    要写的 settings.json。默认 %APPDATA%\ClassBulletinApp\settings.json。
    想先试一试又不影响真机，就指到一个副本上（见 .EXAMPLE 3）。

.PARAMETER DryRun
    只看会改成什么，不落盘。第一次跑建议先加这个，或双击 deploy-check.cmd。

.EXAMPLE
    # 1) 先列班级码表
    powershell -NoProfile -ExecutionPolicy Bypass -File .\写配置.ps1 -ListClasses

.EXAMPLE
    # 2) 按班级码干跑，不动真机配置
    powershell -NoProfile -ExecutionPolicy Bypass -File .\写配置.ps1 -ClassCode 2201 -DryRun

.EXAMPLE
    # 3) 拿一份副本试，完全不动真机配置
    $d = Join-Path $env:TEMP 'cb-try'
    New-Item -ItemType Directory -Force $d | Out-Null
    Copy-Item "$env:APPDATA\ClassBulletinApp\settings.json" "$d\settings.json"
    powershell -NoProfile -ExecutionPolicy Bypass -File .\写配置.ps1 -Class "八年级(22)班" -SettingsPath "$d\settings.json"

.EXAMPLE
    # 4) 真机认班（管理员在教室里跑；双击 deploy.cmd 时不用手输班名）
    powershell -NoProfile -ExecutionPolicy Bypass -File .\写配置.ps1 -Class "八年级(22)班"
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Class,

    [string]$ClassCode,

    [string]$ClassList,

    [string]$DataDir,

    [switch]$ListClasses,

    [string]$SettingsPath,

    # ===== 由管理员在打包前填好，全校同一份 =====
    # 末尾斜杠必须有；账号请用专门的教室机账号，不要用发布机账号
    [string]$FtpUrl      = 'ftp://10.0.0.5/cb/',
    [string]$FtpUser     = 'classroom',
    [string]$FtpPassword = '改成教室机专用口令',

    # 内容同步轮询间隔（秒）。90 台先按 120 秒跑一周，看回执有没有超时再决定降不降
    [int]$PollSeconds = 120,

    [string]$Modules,

    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Write-Step($text) { Write-Host "  $text" -ForegroundColor Gray }
function Write-Ok($text)   { Write-Host "  $text" -ForegroundColor Green }
function Write-Warn($text) { Write-Host "  $text" -ForegroundColor Yellow }

# ---------- 0. 认班：命令行 / 班级码 / 交互菜单 ----------
function Get-ClassRows([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path) -or -not (Test-Path $path)) { return @() }
    try { $items = @(Import-Csv -Path $path -Encoding UTF8) }
    catch { throw "读班级清单失败：$path`n$($_.Exception.Message)" }
    $rows = @()
    foreach ($it in $items) {
        $code = "$($it.Code)".Trim()
        $cls  = "$($it.Class)".Trim()
        if ($cls.Length -eq 0) { continue }
        $rows += [pscustomobject]@{
            Code = $code
            Class = $cls
            Note = "$($it.Note)".Trim()
        }
    }
    return $rows
}

function Show-ClassRows($rows, [string]$path) {
    if ($rows.Count -eq 0) {
        Write-Warn "班级清单为空或不存在：$path"
        Write-Warn "请复制 classes.example.csv 为 classes.csv，并把 Class 列改成课表里的真实班名。"
        return
    }
    Write-Host ""
    Write-Host "可选班级（$path）：" -ForegroundColor Cyan
    for ($i = 0; $i -lt $rows.Count; $i++) {
        $r = $rows[$i]
        $tail = if ($r.Note) { "  $($r.Note)" } else { "" }
        Write-Host ("  {0,2}) [{1}] {2}{3}" -f ($i + 1), $r.Code, $r.Class, $tail)
    }
}

function Resolve-ClassFromRows($rows, [string]$key) {
    if ([string]::IsNullOrWhiteSpace($key)) { return $null }
    $k = $key.Trim()
    $byCode = @($rows | Where-Object { $_.Code -ieq $k })
    if ($byCode.Count -eq 1) { return $byCode[0] }
    $num = 0
    if ([int]::TryParse($k, [ref]$num) -and $num -ge 1 -and $num -le $rows.Count) {
        return $rows[$num - 1]
    }
    return $null
}

if ([string]::IsNullOrWhiteSpace($ClassList)) {
    $ClassList = Join-Path $PSScriptRoot 'classes.csv'
} elseif (-not [System.IO.Path]::IsPathRooted($ClassList)) {
    $ClassList = Join-Path $PSScriptRoot $ClassList
}
$classRows = @(Get-ClassRows $ClassList)
$classSource = '命令行'

if ($ListClasses) {
    Show-ClassRows $classRows $ClassList
    exit 0
}

if (-not [string]::IsNullOrWhiteSpace($ClassCode)) {
    $hit = Resolve-ClassFromRows $classRows $ClassCode
    if ($null -eq $hit) {
        Show-ClassRows $classRows $ClassList
        throw "班级码「$ClassCode」不在班级清单里：$ClassList"
    }
    $Class = $hit.Class
    $classSource = "班级清单（码 $ClassCode）"
} elseif ([string]::IsNullOrWhiteSpace($Class)) {
    if ($classRows.Count -eq 0) {
        throw "没有给 -Class，也没找到班级清单：$ClassList`n请复制 classes.example.csv 为 classes.csv 并填好真实班名。"
    }
    Show-ClassRows $classRows $ClassList
    $answer = (Read-Host "请输入班级码或菜单序号").Trim()
    if ($answer.Length -eq 0) { throw "没有选择班级，已退出。" }
    $hit = Resolve-ClassFromRows $classRows $answer
    if ($null -eq $hit) { throw "输入的班级码 / 序号无效：$answer" }
    $Class = $hit.Class
    $classSource = "班级清单（交互选择 $answer）"
} elseif ($Class -match '^\d{2,6}$') {
    # deploy.cmd 2201：位置参数直接当班级码用，省得实施人员手输中文班名
    $keyUsed = $Class
    $hit = Resolve-ClassFromRows $classRows $keyUsed
    if ($null -eq $hit) {
        Show-ClassRows $classRows $ClassList
        throw "班级码「$keyUsed」不在班级清单里：$ClassList"
    }
    $Class = $hit.Class
    $classSource = "班级清单（码 $keyUsed）"
}

# ---------- 1. 参数校验 ----------
if ($classSource -eq '命令行') {
    # 手输时沿用旧口径：去掉内部空白，避免课表班名带空格导致写错
    $Class = ($Class -replace '\s+', '').Trim()
} else {
    # 从 classes.csv 选出来的班名保持清单原样，和课表 Classes[].Name 一致
    $Class = "$Class".Trim()
}
if ($Class.Length -eq 0) { throw "本班名称不能为空。" }
if ($Class.Length -gt 24) { throw "本班名称太长（$($Class.Length) 字），课表里不会有这种班名。" }
if ($Class -match '[\\/:*?"<>|]') { throw "本班名称里有非法字符：$Class" }

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

# 安装包把正式数据目录登记在 HKCU；没装过 / 老安装则退回默认 AppData。
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    try {
        $reg = Get-ItemProperty -Path 'HKCU:\Software\ClassBulletinApp' -Name 'DataDir' -ErrorAction Stop
        $regDir = "$($reg.DataDir)".Trim().Trim('"')
        if ($regDir.Length -gt 0 -and [System.IO.Path]::IsPathRooted($regDir)) {
            $DataDir = $regDir
        }
    } catch { }
}
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = Join-Path $env:APPDATA 'ClassBulletinApp'
}

if (-not $SettingsPath -or $SettingsPath.Trim().Length -eq 0) {
    $SettingsPath = Join-Path $DataDir 'settings.json'
} elseif (-not [System.IO.Path]::IsPathRooted($SettingsPath)) {
    $SettingsPath = Join-Path $scriptDir $SettingsPath
}
$dir = Split-Path -Parent $SettingsPath
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

Write-Host ""
Write-Host "班级公布栏 · 本机配置写入" -ForegroundColor Cyan
Write-Host "=============================================="
Write-Step "要写的配置：$SettingsPath"
Write-Step "数据目录  ：$DataDir"
Write-Step "认班来源  ：$classSource"
Write-Step "本班      ：$Class"
Write-Step "数据源    ：FTP  $FtpUrl  （账号 $FtpUser）"

if ($FtpPassword -eq '改成教室机专用口令') {
    Write-Warn "FTP 口令还是占位文本，真实部署前请改掉脚本顶部这一行。"
}

# ---------- 2. 读现有配置（没有就从空对象开始） ----------
$exists = Test-Path $SettingsPath
$obj = $null
if ($exists) {
    $raw = Get-Content -Path $SettingsPath -Raw -Encoding UTF8
    if ($raw -and $raw.Trim().Length -gt 0) {
        try { $obj = $raw | ConvertFrom-Json }
        catch { throw "现有 settings.json 不是合法 JSON，先修好它再跑本脚本：$($_.Exception.Message)" }
    }
    if ($null -eq $obj) { Write-Warn "现有 settings.json 是空文件，按新装处理。" }
}
if ($null -eq $obj) { $obj = [pscustomobject]@{ } }

function Set-Fields($target, [hashtable]$map) {
    foreach ($k in $map.Keys) {
        $target | Add-Member -NotePropertyName $k -NotePropertyValue $map[$k] -Force
    }
}
function Get-Field($target, [string]$name) {
    $p = $target.PSObject.Properties[$name]
    if ($null -eq $p) { return $null }
    return $p.Value
}

# ---------- 3. 按机器名错峰：30~150 秒 ----------
# djb2 散列。不能用 GetHashCode()（.NET Core 每次进程哈希种子不同，重跑会变），
# 也不能用字符求和（PC01~PC90 的和很接近，全挤在 30~40 秒，等于没错峰）。
$hash = 5381
foreach ($c in $env:COMPUTERNAME.ToCharArray()) {
    $hash = (($hash * 33) + [int][char]$c) -band 0x7fffffff
}
$delay = 30 + ($hash % 120)
Write-Step ("开机错峰  ：{0} 秒（按机器名 {1} 算，每次重跑都一样）" -f $delay, $env:COMPUTERNAME)

# ---------- 4. 受管字段（只改这些，其余原样保留） ----------
$wanted = @{
    # 数据源：只有 FTP 通道，没有 SMB
    AutoUpdateEnabled         = $true
    UpdateSourceKind          = 'Ftp'
    UpdateFtpUrl              = $FtpUrl
    UpdateFtpUser             = $FtpUser
    UpdateFtpPassword         = $FtpPassword
    UpdateFolderPath          = ''            # FTP 通道不用它
    UpdateIntervalMinutes     = 15            # r284：30→15（教室机默认值拍板）
    UpdateStartupDelaySeconds = $delay
    UpdateConfirmBeforeApply  = $false        # 教室机要无人值守自动更新

    # 班级内容同步
    BoardSyncEnabled            = $true
    BoardSyncRoot               = ''          # 空 = 跟随上面的 FTP 更新源
    BoardSyncPollSeconds        = $PollSeconds
    BoardSyncIsClassroom        = $true
    BoardSyncPopupDuringBreak   = $true
    BoardSyncFullScreenReminder = $true
    BoardSyncVoiceReminder      = $true
    BoardSyncAutoApply          = $true

    # 认班：两处必须同值
    ScheduleKind         = 'Class'
    SelectedClass        = $Class
    BoardSyncClassKey    = $Class
    # 代次置 1：老机器升级时「用 SelectedClass 回填 BoardSyncClassKey」的迁移就到此为止，
    # 之后即使有人在下拉里换了班，也不会把订阅锚点带偏（换班请重跑本脚本）
    BoardSyncClassKeyRev = 1

    # 开机自启 / 自动登录：显式写受限账号，不靠首次启动迁移兜底
    AutoStart = $true
    AutoLogin = $true
    AutoLoginUser     = 'local'            # 电教管理员（受限角色），教室机默认自动登录身份；管理员需本机强提醒确认
    AutoLoginPassword = '000'              # 与程序内置 local 账号密码一致

    # r284 教室机默认值拍板：开机只留控制面板 + 悬浮课表
    AutoShowNotification = $false        # 顶部通知条（跑马灯）默认关
    AutoShowNotice       = $false        # 事项列表便签默认关
    ClassroomLessonScope = 'focus'       # 课程卡只看「正在上 + 接下来两节」
    WeekStartDay         = 1             # 一周从周一开始（数据层仍按周一编号）
}

# 安装时可选模块：不传 -Modules 就完全不碰 EnabledModules（保留安装器复选框 / 教师运行时设置）
if ($PSBoundParameters.ContainsKey('Modules')) {
    $knownModules = @('grades', 'board', 'seat')
    $enabledSet = @($Modules -split '[,;|]' | ForEach-Object { $_.Trim().ToLowerInvariant() } |
                    Where-Object { $_ -and $_ -ne '-none' })
    $em = [pscustomobject]@{}
    foreach ($m in $knownModules) {
        $em | Add-Member -NotePropertyName $m -NotePropertyValue ($enabledSet -contains $m) -Force
    }
    $wanted['EnabledModules'] = $em
    Write-Step "内置模块  ：$(($knownModules | ForEach-Object { "$_=$($em.$_)" }) -join ', ')"
}

$before = @{}
foreach ($k in $wanted.Keys) { $before[$k] = Get-Field $obj $k }
Set-Fields $obj $wanted

# ---------- 5. 提醒：只留上课，下课 / 放学关掉 ----------
# ★ 必须逐层合并：Reminder 整体替换会把弹窗文案、语音、外观预设、
#   小窗位置（老师拖过）一起清掉 —— 这些不归本脚本管。
$reminder = Get-Field $obj 'Reminder'
if ($null -eq $reminder -or -not ($reminder -is [pscustomobject])) {
    $reminder = [pscustomobject]@{ }
    Set-Fields $obj @{ Reminder = $reminder }
}
Set-Fields $reminder @{ Enabled = $true }

$profiles = @{
    ClassStart = @{ Enabled = $true;  LeadSeconds = 120 }  # r284：提前 2 分钟进教室（原 60 秒）
    ClassEnd   = @{ Enabled = $false; LeadSeconds = 0 }
    AfterSchool= @{ Enabled = $false; LeadSeconds = 0 }
}
foreach ($name in $profiles.Keys) {
    $p = Get-Field $reminder $name
    if ($null -eq $p -or -not ($p -is [pscustomobject])) {
        $p = [pscustomobject]@{ }
        Set-Fields $reminder @{ $name = $p }
    }
    Set-Fields $p $profiles[$name]
}

# ---------- 6. 课表里有没有这个班（写错班名 = 显示空白课表） ----------
$schedulePath = Join-Path $dir 'schedule.json'
if (Test-Path $schedulePath) {
    try {
        $sf = Get-Content -Path $schedulePath -Raw -Encoding UTF8 | ConvertFrom-Json
        $names = @($sf.Classes | ForEach-Object { $_.Name } | Where-Object { $_ })
        if ($names.Count -gt 0) {
            if ($names -contains $Class) {
                Write-Ok "课表里找到这个班（共 $($names.Count) 个班）。"
            } else {
                Write-Warn "★ 课表里没有「$Class」这个班名，写进去会显示空白课表。现有班名："
                $names | ForEach-Object { Write-Host "      · $_" -ForegroundColor Yellow }
                if (-not $DryRun) {
                    Write-Warn "本脚本仍会写（可能课表还没下发），但请核对班名是否写错。"
                }
            }
        }
    } catch {
        Write-Warn "读 schedule.json 失败，跳过班名校验：$($_.Exception.Message)"
    }
} else {
    Write-Step "本机还没有 schedule.json（课表未下发），跳过班名校验。"
}

# ---------- 7. 改了什么 ----------
Write-Host ""
Write-Host "将要写入的字段：" -ForegroundColor Cyan
foreach ($k in ($wanted.Keys | Sort-Object)) {
    $old = "$($before[$k])"
    $new = "$($wanted[$k])"
    if ($k -eq 'UpdateFtpPassword') { $new = '******'; if ($old) { $old = '******' } }
    if ($k -eq 'EnabledModules') {
        $new = $wanted[$k] | ConvertTo-Json -Compress
        $old = if ($before[$k]) { $before[$k] | ConvertTo-Json -Compress } else { '(空)' }
    }
    if ($new.Length -eq 0) { $new = '(空)' }        # 空值别在表格里留一格空白
    if ($old.Length -eq 0) { $old = '(空)' }
    $mark = if ($old -eq $new) { '  ' } else { '→ ' }
    Write-Host ("  {0}{1,-26} {2}" -f $mark, $k, $new) -ForegroundColor $(if ($mark -eq '  ') { 'DarkGray' } else { 'White' })
}
Write-Host "  提醒：只开「上课（提前 120 秒）」，下课 / 放学关掉；弹窗文案与外观不动。"

if ($DryRun) {
    Write-Host ""
    Write-Host "（DryRun：没有写盘，上面就是将要改成的样子）" -ForegroundColor Yellow
    exit 0
}

# ---------- 8. 备份 → 原子写 → 回读校验 ----------
if ($exists) {
    $bak = "$SettingsPath.bak-" + (Get-Date -Format 'yyyyMMdd-HHmmss')
    Copy-Item -Path $SettingsPath -Destination $bak -Force
    Write-Step "已备份原配置：$bak"
}

$json = $obj | ConvertTo-Json -Depth 32
$tmp = "$SettingsPath.tmp"
$utf8 = New-Object System.Text.UTF8Encoding($false)   # 不带 BOM，和程序自己写的一致
[System.IO.File]::WriteAllText($tmp, $json, $utf8)
Move-Item -Path $tmp -Destination $SettingsPath -Force

$check = Get-Content -Path $SettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
$a = Get-Field $check 'SelectedClass'
$b = Get-Field $check 'BoardSyncClassKey'
if ("$a" -ne $Class -or "$b" -ne $Class) {
    throw "回读校验失败：SelectedClass=$a / BoardSyncClassKey=$b，期望都是 $Class"
}

Write-Host ""
Write-Ok "已写入 $SettingsPath"
Write-Ok "显示班级 = 订阅班级 = $Class（同值，不会串台）"
Write-Host ""
Write-Host "重启「班级公布栏」后生效。" -ForegroundColor Cyan
Write-Host "换班 / 填错：改 classes.csv 后重跑 deploy.cmd；也可直接传 -Class，两个字段会一起改。" -ForegroundColor Gray
