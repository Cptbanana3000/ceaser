$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
dotnet publish Caesar.App\Caesar.App.csproj -c Release -r win-x64 --self-contained false -o dist
Write-Host "Published Caesar to $PSScriptRoot\dist\Caesar.exe" -ForegroundColor Green
