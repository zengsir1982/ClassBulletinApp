# 成绩统计回归测试入口（PowerShell 版 · 中文路径最稳）
# 用法：在项目根目录右键此文件 →「使用 PowerShell 运行」；或 .\运行成绩测试.ps1
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe  = Join-Path $root "ClassBulletinApp\ParserTest\bin\Debug\net8.0\ParserTest.exe"
$src  = "F:\study\参考资料\成绩表格"
$out  = Join-Path $root ".workbuddy\test-output"

Write-Host "============================================================"
Write-Host "  成绩统计回归测试"
Write-Host "  程序: $exe"
Write-Host "  数据: $src"
Write-Host "  输出: $out"
Write-Host "============================================================"

if (-not (Test-Path $exe)) { Write-Host "[错误] 找不到测试程序，请先编译 ClassBulletinApp。" -ForegroundColor Red; exit 1 }
if (-not (Test-Path $src)) { Write-Host "[错误] 找不到成绩表目录：$src" -ForegroundColor Red; exit 1 }
if (-not (Test-Path $out)) { New-Item -ItemType Directory -Path $out -Force | Out-Null }

& $exe x grades $src $out
$rc = $LASTEXITCODE
Write-Host ""
Write-Host "------------------------------------------------------------"
Write-Host "  退出码: $rc   （0 = 全部通过，1 = 有失败）" -ForegroundColor $(if ($rc -eq 0) { "Green" } else { "Red" })
Write-Host "  脱敏导出样例: $out"
Write-Host "------------------------------------------------------------"
exit $rc
