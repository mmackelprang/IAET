# Install or update the prybar global dotnet tool from local source
# Usage: pwsh scripts/install.ps1

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

Write-Host "Building Prybar CLI..." -ForegroundColor Cyan
dotnet pack "$root/src/Prybar.Cli/Prybar.Cli.csproj" -c Release -o "$root/artifacts/" -v quiet
if ($LASTEXITCODE -ne 0) { Write-Host "Build failed!" -ForegroundColor Red; exit 1 }

# The version never changes, so an update would keep the old build. Remove the tool, then install the new package.
Write-Host "Installing prybar tool..." -ForegroundColor Cyan
if (dotnet tool list -g | Select-String -Quiet '^prybar\.cli\s') {
    dotnet tool uninstall -g Prybar.Cli
    if ($LASTEXITCODE -ne 0) { Write-Host "Uninstall failed! Is prybar still running?" -ForegroundColor Red; exit 1 }
}
dotnet tool install -g Prybar.Cli --source "$root/artifacts/" --version 0.1.0
if ($LASTEXITCODE -ne 0) { Write-Host "Install failed!" -ForegroundColor Red; exit 1 }

Write-Host ""
Write-Host "Done! Run 'prybar --help' to verify." -ForegroundColor Green
prybar --version
