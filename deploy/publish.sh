#!/usr/bin/env bash
# Builds a deploy bundle for the VM. Run on your own machine, from anywhere:
#   deploy/publish.sh                 # Intel/AMD VM (linux-x64)
#   deploy/publish.sh linux-arm64     # ARM VM (also set Scraping__ChromiumPath, see DEPLOY-VM.md)
#   deploy/publish.sh linux-x64 --with-db   # also ship a copy of data/fakediscount.db
# Output: deploy/out/fakediscount-<rid>.tar.gz. Copy it to the VM and run install.sh from inside it.
set -euo pipefail

RID="${1:-linux-x64}"
WITH_DB="${2:-}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/deploy/out"
STAGE="$OUT/fakediscount-$RID"

rm -rf "$STAGE" && mkdir -p "$STAGE"

# Self-contained: the VM needs no .NET runtime installed.
for app in Web Worker; do
  dotnet publish "$ROOT/FakeDiscountDetector.$app" -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=false -o "$STAGE/$(echo "$app" | tr '[:upper:]' '[:lower:]')"
done

cp "$ROOT/FakeDiscountDetector.Infrastructure/Scraping/scrapers.json" "$STAGE/"
cp "$ROOT/training_data.csv" "$STAGE/"
cp "$ROOT"/deploy/{install.sh,fakediscount-web.service,fakediscount-worker.service,fakediscount.env.example,nginx-fakediscount.conf} "$STAGE/"
cp "$ROOT/deploy/journald/fakediscount.conf" "$STAGE/journald-fakediscount.conf"

if [[ "$WITH_DB" == "--with-db" ]]; then
  # A consistent copy even if the apps are running locally.
  sqlite3 "$ROOT/data/fakediscount.db" ".backup '$STAGE/fakediscount.db'"
  echo "Included a copy of data/fakediscount.db"
fi

tar -C "$OUT" -czf "$OUT/fakediscount-$RID.tar.gz" "fakediscount-$RID"
echo "Bundle: $OUT/fakediscount-$RID.tar.gz"
