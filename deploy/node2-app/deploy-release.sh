#!/usr/bin/env bash
# =============================================================================
# BulbsChat – Atomic Release & Automatic Rollback Script (Node 2 @ 192.168.100.101)
# Executed by GitHub Actions deploy.yml on the self-hosted runner.
# =============================================================================
set -euo pipefail

RELEASE_ID="${1:?Usage: deploy-release.sh <release_id> <published_dir>}"
PUBLISHED_DIR="${2:?Usage: deploy-release.sh <release_id> <published_dir>}"
BASE_DIR="/opt/bulbschat"
RELEASES_DIR="$BASE_DIR/releases"
NEW_RELEASE="$RELEASES_DIR/$RELEASE_ID"
CURRENT_LINK="$BASE_DIR/current"
PREVIOUS_LINK="$BASE_DIR/previous"
HEALTH_URL="${HEALTH_URL:-http://127.0.0.1:6969/health}"

echo "=== Deploying BulbsChat release $RELEASE_ID ==="
mkdir -p "$NEW_RELEASE"
cp -a "$PUBLISHED_DIR/." "$NEW_RELEASE/"
chmod -R a+rX "$NEW_RELEASE"

# Record previous release for automatic rollback
PREV_TARGET=""
if [ -L "$CURRENT_LINK" ]; then
  PREV_TARGET="$(readlink -f "$CURRENT_LINK")"
  ln -sfn "$PREV_TARGET" "$PREVIOUS_LINK"
  echo "Saved previous release: $PREV_TARGET"
fi

# Atomically switch symlink to new release
ln -sfn "$NEW_RELEASE" "$CURRENT_LINK"
echo "Switched $CURRENT_LINK -> $NEW_RELEASE"

echo "Restarting bulbschat systemd service..."
sudo /usr/bin/systemctl restart bulbschat

echo "Running health check against $HEALTH_URL..."
HEALTHY=0
for i in $(seq 1 20); do
  BODY="$(curl -fsS --max-time 3 "$HEALTH_URL" 2>/dev/null || true)"
  if [ "$BODY" = "Healthy" ]; then
    HEALTHY=1
    break
  fi
  sleep 1
done

if [ "$HEALTHY" -eq 1 ]; then
  echo "SUCCESS: Release $RELEASE_ID is Healthy!"
  # Keep last 5 releases, prune older ones
  ls -1dt "$RELEASES_DIR"/* 2>/dev/null | tail -n +6 | xargs -r rm -rf
  exit 0
fi

echo "ERROR: Health check FAILED for release $RELEASE_ID! Initiating automatic rollback..."
if [ -n "$PREV_TARGET" ] && [ -d "$PREV_TARGET" ]; then
  ln -sfn "$PREV_TARGET" "$CURRENT_LINK"
  sudo /usr/bin/systemctl restart bulbschat
  sleep 3
  ROLLBACK_BODY="$(curl -fsS --max-time 5 "$HEALTH_URL" 2>/dev/null || true)"
  echo "Rollback target $PREV_TARGET health status: ${ROLLBACK_BODY:-UNHEALTHY}"
else
  echo "WARNING: No previous release available for rollback."
fi

exit 1
