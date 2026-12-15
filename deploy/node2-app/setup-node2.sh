#!/usr/bin/env bash
# =============================================================================
# BulbsChat – Node 2 (192.168.100.101) Processing, Caddy & Self-Hosted Runner Setup
# Usage:
#   bash deploy/node2-app/setup-node2.sh \
#     --db-password '<NODE1_PG_PASSWORD>' \
#     --repo-url 'https://github.com/ShanailKamran/BulbsChat' \
#     --runner-token '<GITHUB_RUNNER_REG_TOKEN>' \
#     [--domain 'bulbschat.example.com']
# =============================================================================
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
NODE2_DIR="$REPO_DIR/deploy/node2-app"

DB_HOST="192.168.100.100"
DB_USER="bulbschat_admin"
DB_NAME="bulbschat"
DB_PASS=""
MONGO_URI="mongodb://192.168.100.100:27017,192.168.100.100:27018/bulbschat_nosql?replicaSet=rsBulbs"
REPO_URL="https://github.com/ShanailKamran/BulbsChat"
RUNNER_TOKEN=""
DOMAIN="192.168.100.101"
SETUP_CADDY=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --db-password)   DB_PASS="$2"; shift 2 ;;
    --repo-url)      REPO_URL="$2"; shift 2 ;;
    --runner-token)  RUNNER_TOKEN="$2"; shift 2 ;;
    --domain)        DOMAIN="$2"; SETUP_CADDY=1; shift 2 ;;
    --with-caddy)    SETUP_CADDY=1; shift 1 ;;
    *) echo "Unknown arg: $1"; exit 1 ;;
  esac
done

echo "=== [1/6] Installing prerequisites (.NET 10 SDK, PostgreSQL client, curl) ==="
sudo apt-get update -qq
sudo apt-get install -y -qq curl gnupg lsb-release ca-certificates libicu-dev postgresql-client

if [ ! -x /usr/share/dotnet/dotnet ]; then
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  sudo bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /usr/share/dotnet
  sudo ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet
fi
dotnet --version

if [ "$SETUP_CADDY" -eq 1 ] && ! command -v caddy >/dev/null 2>&1; then
  sudo apt-get install -y -qq debian-keyring debian-archive-keyring apt-transport-https
  curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/gpg.key' | sudo gpg --dearmor -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg
  curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/debian.deb.txt' | sudo tee /etc/apt/sources.list.d/caddy-stable.list >/dev/null
  sudo apt-get update -qq
  sudo apt-get install -y -qq caddy
fi

echo "=== [2/6] Creating non-root service accounts (bulbschat & bulbsrunner) ==="
id -u bulbschat >/dev/null 2>&1 || sudo useradd --system --home-dir /opt/bulbschat --shell /usr/sbin/nologin bulbschat
id -u bulbsrunner >/dev/null 2>&1 || sudo useradd --create-home --shell /bin/bash bulbsrunner

sudo mkdir -p /opt/bulbschat/releases /etc/bulbschat
sudo chown -R bulbsrunner:bulbschat /opt/bulbschat
sudo chmod 755 /opt/bulbschat /opt/bulbschat/releases

echo "=== [3/6] Writing runtime environment secrets to /etc/bulbschat/bulbschat.env ==="
if [ -n "$DB_PASS" ]; then
  sudo tee /etc/bulbschat/bulbschat.env >/dev/null <<EOF
ConnectionStrings__DefaultConnection=Host=${DB_HOST};Port=5432;Database=${DB_NAME};Username=${DB_USER};Password=${DB_PASS}
ConnectionStrings__ReplicaConnection=Host=${DB_HOST};Port=5433;Database=${DB_NAME};Username=${DB_USER};Password=${DB_PASS}
Mongo__ConnectionString=${MONGO_URI}
EOF
  sudo chown root:bulbschat /etc/bulbschat/bulbschat.env
  sudo chmod 640 /etc/bulbschat/bulbschat.env
fi

echo "=== [4/6] Installing bulbschat.service, deploy script & scoped sudoers ==="
sudo cp "$NODE2_DIR/bulbschat.service" /etc/systemd/system/bulbschat.service
sudo cp "$NODE2_DIR/deploy-release.sh" /opt/bulbschat/deploy-release.sh
sudo chmod 755 /opt/bulbschat/deploy-release.sh
sudo chown bulbsrunner:bulbschat /opt/bulbschat/deploy-release.sh

sudo tee /etc/sudoers.d/bulbsrunner >/dev/null <<'EOF'
bulbsrunner ALL=(root) NOPASSWD: /usr/bin/systemctl restart bulbschat, /usr/bin/systemctl status bulbschat, /usr/bin/systemctl is-active bulbschat
EOF
sudo chmod 440 /etc/sudoers.d/bulbsrunner

sudo systemctl daemon-reload
sudo systemctl enable bulbschat

echo "=== [5/6] Caddy Reverse Proxy ==="
if [ "$SETUP_CADDY" -eq 1 ]; then
  sudo cp "$NODE2_DIR/Caddyfile" /etc/caddy/Caddyfile
  if [ "$DOMAIN" != "192.168.100.101" ]; then
    sudo sed -i "s|{\$BULBSCHAT_DOMAIN:192.168.100.101}|${DOMAIN}|g" /etc/caddy/Caddyfile
    sudo sed -i "/tls internal/d" /etc/caddy/Caddyfile
  fi
  sudo systemctl enable --now caddy
  sudo systemctl reload caddy
else
  echo "Skipping Caddy setup (local testing directly on http://192.168.100.101:6969). Pass --with-caddy later when ready."
fi

echo "=== [6/6] Installing GitHub Actions Self-Hosted Runner (non-root user: bulbsrunner) ==="
if [ -n "$RUNNER_TOKEN" ]; then
  RUNNER_VER="$(curl -fsSL https://api.github.com/repos/actions/runner/releases/latest | grep -oE '"tag_name"[[:space:]]*:[[:space:]]*"v[^"]+"' | head -n1 | sed -E 's/.*"v([^"]+)"/\1/')"
  echo "Installing GitHub Actions Runner v${RUNNER_VER}..."
  sudo -u bulbsrunner bash -c "
    set -euo pipefail
    rm -rf /home/bulbsrunner/actions-runner
    mkdir -p /home/bulbsrunner/actions-runner
    cd /home/bulbsrunner/actions-runner
    curl -fsSL -o actions-runner.tar.gz https://github.com/actions/runner/releases/download/v${RUNNER_VER}/actions-runner-linux-x64-${RUNNER_VER}.tar.gz
    tar xzf actions-runner.tar.gz
    rm -f actions-runner.tar.gz
    ./config.sh --unattended --replace --url '${REPO_URL}' --token '${RUNNER_TOKEN}' --name 'bulbschat-node2' --labels 'self-hosted,linux,x64,bulbschat-node2'
  "
  cd /home/bulbsrunner/actions-runner
  sudo ./svc.sh uninstall >/dev/null 2>&1 || true
  sudo ./svc.sh install bulbsrunner
  sudo ./svc.sh start
  echo "Self-hosted runner v${RUNNER_VER} installed and started as systemd service!"
else
  echo "Skipped runner registration (pass --runner-token <TOKEN> to register automatically)."
fi

echo "=== Node 2 (192.168.100.101) Setup Complete! ==="
