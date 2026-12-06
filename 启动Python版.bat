@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

set "APP=."
if not exist "%APP%\teatool.py" if exist "%~dp0app\teatool.py" set "APP=%~dp0app"

set "PY="
where python >nul 2>nul && set "PY=python"
if not defined PY where py >nul 2>nul && set "PY=py -3"
if not defined PY where python3 >nul 2>nul && set "PY=python3"
if not defined PY (
    echo 未找到 Python 3.9+。请先安装：https://www.python.org/downloads/
    echo 或直接使用 TeaTool-WPF 自包含版（无需 Python）。
    pause
    exit /b 1
)

start "" %PY% "%APP%\teatool.py"