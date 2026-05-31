#!/usr/bin/env bash
# MyVibe release script — run on the server as root after uploading
# server.tar.gz, app.zip and version.txt to $STAGE (default /root).
#
#   1. validates the three staged files exist
#   2. stops the service, backs up the current install
#   3. deploys the new server binary (preserving appsettings.json)
#   4. publishes the new client into updates/ for the auto-updater
#   5. restarts, verifies the served hash matches version.txt
#   6. only on success: deletes the staged files so their absence = released
set -euo pipefail

APP=/root/server-linux
SVC=myvibe
STAGE=${1:-/root}

SERVER_TAR="$STAGE/server.tar.gz"
APP_ZIP="$STAGE/app.zip"
VERSION_TXT="$STAGE/version.txt"
BACKUP="$STAGE/server-linux-backup-$(date +%Y%m%d-%H%M%S).tar.gz"

echo "==> MyVibe release $(date)"

# 1. sanity checks
missing=0
for f in "$SERVER_TAR" "$APP_ZIP" "$VERSION_TXT"; do
    [[ -f "$f" ]] || { echo "    MISSING: $f"; missing=1; }
done
[[ $missing -eq 0 ]] || { echo "Aborting: upload all three files to $STAGE first."; exit 1; }

NEWHASH=$(tr -d '[:space:]' < "$VERSION_TXT")
echo "==> client version to publish: $NEWHASH"

# 2. stop + backup (keep only the 3 most recent backups)
echo "==> stopping $SVC"
systemctl stop "$SVC"
echo "==> backing up current install -> $BACKUP"
tar -czf "$BACKUP" -C "$APP" .
ls -t "$STAGE"/server-linux-backup-*.tar.gz 2>/dev/null | tail -n +4 | xargs -r rm -f

# 3. deploy server binary, preserving prod appsettings.json
CFG_BAK=$(mktemp)
[[ -f "$APP/appsettings.json" ]] && cp "$APP/appsettings.json" "$CFG_BAK"
echo "==> extracting new server"
tar -xzf "$SERVER_TAR" -C "$APP"
chmod +x "$APP/ChatApp.Server"
[[ -s "$CFG_BAK" ]] && cp "$CFG_BAK" "$APP/appsettings.json"
rm -f "$CFG_BAK"

# 4. publish client into updates/
echo "==> updating client package in updates/"
mkdir -p "$APP/updates"
cp "$APP_ZIP" "$APP/updates/app.zip"
cp "$VERSION_TXT" "$APP/updates/version.txt"

# 5. start + verify
echo "==> starting $SVC"
systemctl start "$SVC"
sleep 3
if ! systemctl is-active --quiet "$SVC"; then
    echo "!! service is not active. Last log lines:"
    journalctl -u "$SVC" -n 40 --no-pager || true
    echo "!! staged files KEPT for retry. Rollback: tar -xzf $BACKUP -C $APP && systemctl restart $SVC"
    exit 1
fi

SERVED=$(curl -s http://localhost:5000/api/update/check || true)
echo "==> update endpoint reports: $SERVED"

if [[ "$SERVED" != *"$NEWHASH"* ]]; then
    echo "!! served hash does not match $NEWHASH — staged files KEPT for investigation."
    exit 1
fi

# 6. success: remove staged files so their absence confirms the release
echo "==> removing staged upload files"
rm -f "$SERVER_TAR" "$APP_ZIP" "$VERSION_TXT"

echo "==> OK. Released client $NEWHASH. Backup kept at $BACKUP"
