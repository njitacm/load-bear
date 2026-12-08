#!/usr/bin/env bash
set -euo pipefail

export DEBIAN_FRONTEND=noninteractive
apt-get update -y
apt-get install -y --no-install-recommends ca-certificates curl libsqlite3-0 libsqlite3-dev

DOTNET_VERSION="10.0.404"
DOTNET_DIR="/usr/local/share/dotnet"
INSTALLER="/tmp/dotnet-install.sh"

curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$INSTALLER"
bash "$INSTALLER" --version "$DOTNET_VERSION" --install-dir "$DOTNET_DIR"
rm -f "$INSTALLER"
ln -sf "$DOTNET_DIR/dotnet" /usr/local/bin/dotnet
