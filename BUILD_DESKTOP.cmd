@echo off
setlocal
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET SDK 10 belum ditemukan. Gunakan paket aplikasi Windows bila tidak ingin build.
  pause
  exit /b 1
)
dotnet publish desktop\RmsCollector.Desktop.csproj -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=10.0.15 -p:NuGetLockFilePath=packages.win-x64.lock.json -p:RestoreLockedMode=false -o publish\desktop-win-x64
if errorlevel 1 (
  echo Build gagal. Periksa output di atas.
  pause
  exit /b 1
)
echo Selesai: publish\desktop-win-x64\RmsCollector.Desktop.exe
pause
