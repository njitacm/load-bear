#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ -x /usr/lib/go-1.22/bin/go ]]; then GO=/usr/lib/go-1.22/bin/go; else GO=go; fi
CGO_ENABLED=1 "$GO" build -trimpath -o server main.go sqlite.go transport.go
