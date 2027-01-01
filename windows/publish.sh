#!/bin/bash
# Windows 用の単体で動く Windens.exe を windows/dist に作る (Mac でも実行可)
set -euo pipefail
cd "$(dirname "$0")"
DOTNET=dotnet; [ -x ../.dotnet/dotnet ] && DOTNET=../.dotnet/dotnet
RID="${1:-win-x64}"
COMMON=(-c Release -r "$RID" --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none)

# サービスは SYSTEM で動くので、一時フォルダに DLL を展開する IncludeNativeLibrariesForSelfExtract は使わない
# (一般の権限で書き込める場所から DLL を読み込むと、権限昇格の穴になる)
SERVICE="$PWD/Windens.Service/obj/publish-$RID"
rm -rf "$SERVICE"
"$DOTNET" publish Windens.Service "${COMMON[@]}" -o "$SERVICE"
if [ "$(ls "$SERVICE")" != Windens.Service.exe ]; then
  echo "error: サービスが 1 つのファイルになっていません:" >&2; ls "$SERVICE" >&2; exit 1
fi

"$DOTNET" publish Windens.App "${COMMON[@]}" -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:ServiceExe="$SERVICE/Windens.Service.exe" -o dist
