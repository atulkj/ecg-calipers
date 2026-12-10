@echo off
rem Builds EcgCalipers.exe (single file, no installer, no admin rights needed to run).
rem Needs the .NET 10 SDK on the machine that builds it (not on the machine that runs it).
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo The .NET SDK was not found. Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0
  echo No admin rights? Use the per-user install script instead: https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script
  exit /b 1
)

echo === Running tests (calibration, QTc, grid detector, your sample ECGs) ===
dotnet run --project tests\EcgCalipers.Tests -c Release
if errorlevel 1 (
  echo Tests failed; not building the app.
  exit /b 1
)

echo.
echo === Building EcgCalipers.exe ===
dotnet publish src\EcgCalipers.App -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  -o publish
if errorlevel 1 exit /b 1

echo.
echo Done: %~dp0publish\EcgCalipers.exe
echo Copy that one file anywhere and double-click it.
