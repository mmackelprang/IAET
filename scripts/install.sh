#!/usr/bin/env bash
# Install or update the iaet global dotnet tool from local source
# Usage: bash scripts/install.sh

set -e
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

echo "Building IAET CLI..."
dotnet pack "$ROOT/src/Iaet.Cli/Iaet.Cli.csproj" -c Release -o "$ROOT/artifacts/" -v quiet

echo "Installing iaet tool..."
# The version never changes, so an update would keep the old build. Remove the tool, then install the new package.
if dotnet tool list -g | grep -qi '^iaet\.cli[[:space:]]'; then
  dotnet tool uninstall -g Iaet.Cli
fi
dotnet tool install -g Iaet.Cli --source "$ROOT/artifacts/" --version 0.1.0

echo ""
echo "Done! Run 'iaet --help' to verify."
iaet --version
