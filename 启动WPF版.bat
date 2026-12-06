@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

set "EXE=dotnet\TeaTool.Wpf\bin\Release\net8.0-windows\TeaTool.Wpf.exe"
if not exist "%EXE%" set "EXE=dotnet\TeaTool.Wpf\bin\Debug\net8.0-windows\TeaTool.Wpf.exe"
if not exist "%EXE%" set "EXE=app\TeaTool.Wpf.exe"
if not exist "%EXE%" (
    echo 未找到 WPF 界面。请先构建：
    echo     dotnet build dotnet\TeaTool.Wpf\TeaTool.Wpf.csproj -c Release
    pause
    exit /b 1
)

start "" "%EXE%"