#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/User0332.LoadBear"
exec dotnet bin/Release/net10.0/User0332.LoadBear.dll
