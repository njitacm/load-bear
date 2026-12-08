#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/User0332.LoadBear"
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
