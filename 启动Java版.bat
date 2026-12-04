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
  start "" "C:\Program Files\Java\jdk-21.0.10\bin\javaw.exe" -jar "TeaTool.jar"
)
