@echo off
setlocal
set "ROOT=%~dp0"
set "PYTHONIOENCODING=utf-8"
echo ============================================================
echo   一键体检：控件被吃掉 / 花名册排序筛选 / 全字段补空 / QA / ParserTest
echo   数据目录强制隔离到 %%TEMP%%\cb_checks，不触碰真机数据
echo ============================================================
echo.
python "%ROOT%.workbuddy\roster_checks.py"
set "RC=%ERRORLEVEL%"
echo.
echo ------------------------------------------------------------
echo   Exit code: %RC%   (0 = ALL PASSED, 1 = has failures)
echo ------------------------------------------------------------
echo.
if "%~1"=="" pause
exit /b %RC%
