@echo off
rem Checks the grid detector against your own screenshots.
rem   bench.cmd C:\path\to\screenshots --scale 1.25
rem Name each PNG with your EP Calipers calibration as the last number, e.g. muse_zoom2_147.png
rem --scale is your Windows display scaling (1.25 for 125%%). Add --verbose to see what it decided.
setlocal
cd /d "%~dp0"
dotnet run --project tools\EcgCalipers.Bench -c Release -- %*
