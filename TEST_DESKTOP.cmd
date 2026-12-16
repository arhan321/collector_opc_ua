@echo off
setlocal
cd /d "%~dp0"
dotnet run --project tests-sql\RmsCollector.SqlRegistry.Tests.csproj -c Release
if errorlevel 1 goto failed
dotnet run --project tests-desktop\RmsCollector.Desktop.Tests.csproj -c Release
if errorlevel 1 goto failed
dotnet run --project tests-opcua\RmsCollector.OpcUa.Tests.csproj -c Release
if errorlevel 1 goto failed
echo Tes koordinasi SQL, desktop-core dan OPC UA berhasil. SQL asli belum diuji oleh test fake. Interface Windows dan robot fisik perlu uji lokal.
pause
exit /b 0
:failed
echo Tes gagal. Periksa output di atas.
pause
exit /b 1
