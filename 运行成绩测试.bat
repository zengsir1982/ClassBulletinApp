@echo off
setlocal
set "ROOT=%~dp0"
set "EXE=%ROOT%ClassBulletinApp\ParserTest\bin\Debug\net8.0\ParserTest.exe"
set "SRC=F:\study\参考资料\成绩表格"
set "OUT=%ROOT%.workbuddy\test-output"

echo ============================================================
echo   [Grades] regression test
echo   Program : %EXE%
echo   Source  : %SRC%
echo   Output  : %OUT%
echo ============================================================
echo.

if not exist "%EXE%" goto NOEXE
if not exist "%SRC%" goto NOSRC
if not exist "%OUT%" mkdir "%OUT%"

"%EXE%" x grades "%SRC%" "%OUT%"
set "RC=%ERRORLEVEL%"
echo.
echo ------------------------------------------------------------
echo   Exit code: %RC%   (0 = ALL PASSED, 1 = has failures)
echo   Masked export samples: %OUT%
echo ------------------------------------------------------------
echo.
if "%~1"=="" pause
exit /b %RC%

:NOEXE
echo [ERROR] Test program not found: %EXE%
echo Please build ClassBulletinApp first.
echo.
if "%~1"=="" pause
exit /b 1

:NOSRC
echo [ERROR] Source folder not found: %SRC%
echo.
if "%~1"=="" pause
exit /b 1
