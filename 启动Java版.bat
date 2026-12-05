@echo off
cd /d "%~dp0"
if not exist "TeaTool.jar" (
  echo TeaTool.jar not found.
  pause
  exit /b 1
)
where javaw >nul 2>nul
if %errorlevel%==0 (
  start "" javaw -jar "TeaTool.jar"
) else (
  echo Java not found. Please install Java 21 or newer.
  pause
)
