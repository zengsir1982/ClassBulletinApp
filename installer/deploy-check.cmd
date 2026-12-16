@echo off
chcp 65001 >nul
setlocal
set "PS1="
for %%F in ("%~dp0*.ps1") do set "PS1=%%~fF"
if not defined PS1 (
  echo Cannot find the config ps1 in this folder.
  exit /b 2
)
if not exist "%~dp0classes.csv" (
  echo classes.csv not found. Copy classes.example.csv to classes.csv and edit it.
  exit /b 2
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS1%" -ClassList "%~dp0classes.csv" -DryRun %*
exit /b %ERRORLEVEL%
