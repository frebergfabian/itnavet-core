#!/usr/bin/env bash
# Bygger och signerar referensmodul och referensplugin med en lokal UTVECKLINGSNYCKEL.
# Nyckeln skapas i .local/dev-publisher och märks development=true; produktionsprofilen nekar den.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
OUT="$ROOT/.local/packages"
KEYS="$ROOT/.local/dev-publisher"
TOOL=(dotnet run --project "$ROOT/src/ITNavet.PackageTool" --)
mkdir -p "$OUT"
if [ ! -f "$KEYS/private.pem" ]; then
  "${TOOL[@]}" keygen --out "$KEYS" --key-id dev-local --development
fi
for ext in reference-module:ITNavet.Reference reference-plugin:ITNavet.ReferencePlugin; do
  dir="${ext%%:*}"; asm="${ext##*:}"
  dotnet build "$ROOT/extensions/$dir/src" -c Release >/dev/null
  stage="$(mktemp -d)"
  cp -r "$ROOT/extensions/$dir/package/." "$stage/"
  mkdir -p "$stage/lib"
  cp "$ROOT/extensions/$dir/src/bin/Release/net10.0/$asm.dll" "$stage/lib/"
  "${TOOL[@]}" build --source "$stage" --key "$KEYS/private.pem" --key-id dev-local --out "$OUT/$dir.itnpkg"
  rm -rf "$stage"
done
# Tillitslista för lokal utveckling (Packages:TrustStorePath).
python3 - "$KEYS/trust-entry.json" "$ROOT/.local/trust.json" <<'PY'
import json, sys
entry = json.load(open(sys.argv[1])); entry["publisher"] = "Lokal utveckling"
json.dump({"publishers": [entry]}, open(sys.argv[2], "w"), indent=2)
PY
echo "Paket i $OUT. Tillitslista: $ROOT/.local/trust.json"
