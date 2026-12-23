# Install or update the iaet global dotnet tool from local source
# Usage: pwsh scripts/install.ps1

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

Write-Host "Building IAET CLI..." -ForegroundColor Cyan
dotnet pack "$root/src/Iaet.Cli/Iaet.Cli.csproj" -c Release -o "$root/artifacts/" -v quiet
if ($LASTEXITCODE -ne 0) { Write-Host "Build failed!" -ForegroundColor Red; exit 1 }

# The version never changes, so an update would keep the old build. Remove the tool, then install the new package.
Write-Host "Installing iaet tool..." -ForegroundColor Cyan
if (dotnet tool list -g | Select-String -Quiet '^iaet\.cli\s') {
    dotnet tool uninstall -g Iaet.Cli
    if ($LASTEXITCODE -ne 0) { Write-Host "Uninstall failed! Is iaet still running?" -ForegroundColor Red; exit 1 }
}
dotnet tool install -g Iaet.Cli --source "$root/artifacts/" --version 0.1.0
if ($LASTEXITCODE -ne 0) { Write-Host "Install failed!" -ForegroundColor Red; exit 1 }

Write-Host ""
Write-Host "Done! Run 'iaet --help' to verify." -ForegroundColor Green
iaet --version
