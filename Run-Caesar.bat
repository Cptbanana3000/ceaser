@echo off
cd /d "%~dp0"
if exist "dist\Caesar.exe" (
    start "" "dist\Caesar.exe"
) else if exist "Caesar.App\bin\Release\net8.0-windows\Caesar.exe" (
    start "" "Caesar.App\bin\Release\net8.0-windows\Caesar.exe"
) else (
    dotnet run --project Caesar.App -c Release
)
