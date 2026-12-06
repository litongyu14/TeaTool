@echo off
rem ================================================================
rem  TeaTool self-contained launcher
rem  Bundled .NET runtime: DOTNET_ROOT points to the local runtime folder.
rem  (ASCII only on purpose: cmd.exe mis-parses UTF-8 batch files that
rem   contain multi-byte characters, even with chcp 65001.)
rem ================================================================
setlocal enableextensions
pushd "%~dp0"

set "TEA_ROOT=%~dp0"
set "TEA_APP=%TEA_ROOT%app\TeaTool.Wpf.exe"
set "DOTNET_ROOT=%TEA_ROOT%runtime"
set "DOTNET_ROOT_X64=%TEA_ROOT%runtime"
set "DOTNET_MULTILEVEL_LOOKUP=0"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"

if not exist "%TEA_APP%" goto :no_app
if not exist "%DOTNET_ROOT%\host\fxr" goto :no_runtime

popd
start "" "%TEA_APP%"
exit /b 0

:no_app
echo.
echo [TeaTool] app\TeaTool.Wpf.exe not found.
echo Please extract the whole zip: app\ and runtime\ must sit next to this file.
echo.
popd
pause
exit /b 1

:no_runtime
echo.
echo [TeaTool] Bundled .NET runtime is missing (runtime\host\fxr).
echo Please download the complete TeaTool-WPF package again.
echo.
popd
pause
exit /b 1
