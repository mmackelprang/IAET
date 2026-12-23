#!/usr/bin/env bash
# Install or update the prybar global dotnet tool from local source
# Usage: bash scripts/install.sh

set -e
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

echo "Building Prybar CLI..."
dotnet pack "$ROOT/src/Prybar.Cli/Prybar.Cli.csproj" -c Release -o "$ROOT/artifacts/" -v quiet

echo "Installing prybar tool..."
# The version never changes, so an update would keep the old build. Remove the tool, then install the new package.
if dotnet tool list -g | grep -qi '^prybar\.cli[[:space:]]'; then
  dotnet tool uninstall -g Prybar.Cli
fi
dotnet tool install -g Prybar.Cli --source "$ROOT/artifacts/" --version 0.1.0

echo ""
echo "Done! Run 'prybar --help' to verify."
prybar --version
