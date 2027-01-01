#!/bin/bash
# Windows 用の Windens.exe と、配布用の zip を windows/dist に作る (Mac でも実行可)
# .NET 本体は同梱しない。同梱すると .NET Library License などの再配布条件が加わり、脆弱性の修正も自分で配り直すことになる
set -euo pipefail
cd "$(dirname "$0")"
DOTNET="${DOTNET:-dotnet}"; [ -x ../.dotnet/dotnet ] && DOTNET=../.dotnet/dotnet
RID="${1:-win-x64}"
COMMON=(-c Release -r "$RID" --no-self-contained -p:PublishSingleFile=true -p:DebugType=none)

SERVICE="$PWD/Windens.Service/obj/publish-$RID"
rm -rf "$SERVICE" dist
"$DOTNET" publish Windens.Service "${COMMON[@]}" -o "$SERVICE"
if [ "$(ls "$SERVICE")" != Windens.Service.exe ]; then
  echo "error: サービスが 1 つのファイルになっていません:" >&2; ls "$SERVICE" >&2; exit 1
fi

"$DOTNET" publish Windens.App "${COMMON[@]}" -p:ServiceExe="$SERVICE/Windens.Service.exe" -o dist
cp ../LICENSE dist/LICENSE.txt
cp ../THIRD-PARTY-NOTICES.txt dist/
(cd dist && zip -q "Windens-$RID.zip" Windens.exe LICENSE.txt THIRD-PARTY-NOTICES.txt)
ls -l dist
