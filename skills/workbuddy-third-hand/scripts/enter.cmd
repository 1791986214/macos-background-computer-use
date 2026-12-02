@echo off
setlocal DisableDelayedExpansion
if defined WB_NODE if exist "%WB_NODE%" goto ready
where node.exe >nul 2>&1
if not errorlevel 1 goto pathnode
if exist "%USERPROFILE%\nodejs\node.exe" set "WB_NODE=%USERPROFILE%\nodejs\node.exe"
if defined WB_NODE if exist "%WB_NODE%" goto configured
for /d %%D in ("%USERPROFILE%\.workbuddy\binaries\node\versions\*") do if exist "%%~fD\node.exe" set "WB_NODE=%%~fD\node.exe"
if defined WB_NODE if exist "%WB_NODE%" goto configured
goto fallback
:pathnode
set "WB_NODE=node.exe"
:configured
:ready
if "%~1"=="" goto check
if /i "%~1"=="--force" goto check
if /i "%~1"=="--check-only" goto check
if "%~1"=="--" goto check
"%WB_NODE%" "%~dp0preflight.cjs" -- %*
exit /b %errorlevel%
:check
"%WB_NODE%" "%~dp0preflight.cjs" %*
exit /b %errorlevel%
:fallback
>&2 echo Third Hand: Node unavailable; using the installed engine.
if not defined WBCU_BIN set "WBCU_BIN=%LOCALAPPDATA%\Programs\wbcu\wbcu.exe"
if "%~1"=="" goto localversion
if /i "%~1"=="--force" goto localversion
if /i "%~1"=="--check-only" goto localversion
if "%~1"=="--" goto separator
"%WBCU_BIN%" %*
exit /b %errorlevel%
:separator
if /i "%~2"=="version" goto localversion
>&2 echo Use enter.cmd with the native arguments directly when Node is unavailable.
exit /b 2
:localversion
"%WBCU_BIN%" version
exit /b %errorlevel%
