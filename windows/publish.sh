#!/bin/bash
# Windows 用の単体で動く Windens.exe を windows/dist に作る (Mac でも実行可)
set -euo pipefail
cd "$(dirname "$0")"
DOTNET=dotnet; [ -x ../.dotnet/dotnet ] && DOTNET=../.dotnet/dotnet
"$DOTNET" publish Windens.App -c Release -r "${1:-win-x64}" --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist
