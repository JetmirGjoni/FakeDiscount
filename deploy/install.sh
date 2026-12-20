#!/usr/bin/env bash
# Installs or upgrades FakeDiscount on a Debian/Ubuntu VM. Run as root from inside the
# extracted bundle:   sudo ./install.sh
# Safe to run again for upgrades: the database, training data and env file are kept.
set -euo pipefail

[[ $EUID -eq 0 ]] || { echo "Run as root (sudo ./install.sh)"; exit 1; }
HERE="$(cd "$(dirname "$0")" && pwd)"
APP=/opt/fakediscount
DATA=/var/lib/fakediscount
ETC=/etc/fakediscount

echo "==> Packages (nginx, sqlite3, Chrome's libraries)"
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
apt-get install -y -q nginx sqlite3 ca-certificates fonts-liberation \
  libnss3 libatk1.0-0 libatk-bridge2.0-0 libcups2 libdrm2 libgbm1 libxkbcommon0 \
  libxcomposite1 libxdamage1 libxfixes3 libxrandr2 libpango-1.0-0 libcairo2 libx11-xcb1 libxshmfence1
# Renamed in Ubuntu 24.04.
apt-get install -y -q libasound2t64 2>/dev/null || apt-get install -y -q libasound2

echo "==> User and folders"
id fakediscount &>/dev/null || useradd --system --home-dir "$DATA" --shell /usr/sbin/nologin fakediscount
mkdir -p "$APP" "$DATA/backups" "$ETC"

echo "==> Stopping services (if running)"
systemctl stop fakediscount-worker fakediscount-web 2>/dev/null || true

echo "==> App files"
rm -rf "$APP/web" "$APP/worker"
cp -r "$HERE/web" "$HERE/worker" "$APP/"
chmod +x "$APP/web/FakeDiscountDetector.Web" "$APP/worker/FakeDiscountDetector.Worker"

# The store list ships with each release; the data below is only seeded the first time.
cp "$HERE/scrapers.json" "$DATA/scrapers.json"
[[ -f "$DATA/training_data.csv" ]] || cp "$HERE/training_data.csv" "$DATA/"
if [[ -f "$HERE/fakediscount.db" && ! -f "$DATA/fakediscount.db" ]]; then
  cp "$HERE/fakediscount.db" "$DATA/"
  echo "    seeded the database from the bundle"
fi
chown -R fakediscount:fakediscount "$DATA"

if [[ ! -f "$ETC/fakediscount.env" ]]; then
  cp "$HERE/fakediscount.env.example" "$ETC/fakediscount.env"
  echo "    created $ETC/fakediscount.env: put your Gemini key in it"
fi
chown root:fakediscount "$ETC/fakediscount.env"
chmod 640 "$ETC/fakediscount.env"

echo "==> systemd, journald, nginx"
cp "$HERE/fakediscount-web.service" "$HERE/fakediscount-worker.service" /etc/systemd/system/
mkdir -p /etc/systemd/journald.conf.d
cp "$HERE/journald-fakediscount.conf" /etc/systemd/journald.conf.d/fakediscount.conf
systemctl restart systemd-journald

if [[ ! -f /etc/nginx/sites-available/fakediscount ]]; then
  cp "$HERE/nginx-fakediscount.conf" /etc/nginx/sites-available/fakediscount
  ln -sf /etc/nginx/sites-available/fakediscount /etc/nginx/sites-enabled/fakediscount
  rm -f /etc/nginx/sites-enabled/default
fi
nginx -t && systemctl reload nginx

systemctl daemon-reload
systemctl enable --now fakediscount-web fakediscount-worker

echo
echo "Done. Check:  systemctl status fakediscount-worker fakediscount-web"
echo "Logs:         journalctl -u fakediscount-worker -f"
echo "Health:       curl -s localhost/health"
grep -q '^Gemini__ApiKey=$' "$ETC/fakediscount.env" && \
  echo "NOTE: no Gemini key yet. Edit $ETC/fakediscount.env, then: systemctl restart fakediscount-worker fakediscount-web"
exit 0
