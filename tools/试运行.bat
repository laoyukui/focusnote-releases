@echo off
setlocal
cd /d "%~dp0.."
set "DOTNET=%USERPROFILE%\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"

taskkill /F /IM FocusNote.exe >nul 2>&1
echo 正在编译（约 40 秒，不用安装）...
"%DOTNET%" build src\FocusNote\FocusNote.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained -p:DebugType=None -p:DebugSymbols=false
if errorlevel 1 (
  echo.
  echo 编译失败，请看上面的报错信息。
  pause
  exit /b 1
)

start "" "src\FocusNote\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\FocusNote.exe"
exit /b 0
