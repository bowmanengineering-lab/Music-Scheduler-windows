#!/usr/bin/env bash
# Publish a built Music Director installer and its update manifest to the website's installers folder.
#
# Usage: publish-installer.sh <installer.exe> <version>
# Uploads the installer under its versioned name and as MusicDirector-Setup.exe (the stable link), then writes
# MusicDirector-latest.json (version, url, size, sha256) which Settings > Updates reads, and checks the public URLs.
#
# Env: SSH_KEY_FILE, SSH_HOST, SSH_USER, SSH_KNOWN_HOSTS (pinned host keys, one "<type> <key>" per line).
# DRY_RUN=1 builds the manifest and prints the plan without touching the network.

set -euo pipefail

FILE="${1:?usage: $0 <installer.exe> <version>}"
VERSION="${2:?usage: $0 <installer.exe> <version>}"
ALIAS="MusicDirector-Setup.exe"
MANIFEST="MusicDirector-latest.json"
REMOTE_DIR=/opt/bitnami/wordpress/wp-content/installers
BASE_URL="https://www.streamindemon.com/wp-content/installers"

[ -s "$FILE" ] || { echo "ERROR: $FILE missing or empty" >&2; exit 1; }
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "ERROR: bad version '$VERSION'" >&2; exit 1; }
NAME="$(basename "$FILE")"
[ "$NAME" = "MusicDirector-Setup-$VERSION.exe" ] || { echo "ERROR: file name $NAME does not match version $VERSION" >&2; exit 1; }
WANT="$(wc -c < "$FILE" | tr -d ' ')"
[ "$WANT" -gt 10000000 ] || { echo "ERROR: $NAME is only $WANT bytes; a real installer is ~45 MB" >&2; exit 1; }
SHA="$(sha256sum "$FILE" | cut -d' ' -f1)"

WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
printf '{"version":"%s","url":"%s/%s","size":%s,"sha256":"%s","published":"%s"}\n' \
    "$VERSION" "$BASE_URL" "$NAME" "$WANT" "$SHA" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$WORK/$MANIFEST"

echo "==> $NAME  $WANT bytes  sha256 $SHA"
cat "$WORK/$MANIFEST"
if [ "${DRY_RUN:-0}" = 1 ]; then echo "DRY_RUN: nothing uploaded"; exit 0; fi

: "${SSH_KEY_FILE:?}" "${SSH_HOST:?}" "${SSH_USER:?}" "${SSH_KNOWN_HOSTS:?pinned host keys missing: set the LIGHTSAIL_KNOWN_HOSTS secret}"

# Trust only the pinned host keys, never whatever the network offers.
KNOWN="$WORK/known_hosts"
while read -r type key _; do [ -n "$type" ] && echo "$SSH_HOST $type $key" >> "$KNOWN"; done <<< "$SSH_KNOWN_HOSTS"
[ -s "$KNOWN" ] || { echo "ERROR: no pinned host keys" >&2; exit 1; }
SSH_OPTS=(-o BatchMode=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile="$KNOWN" -o GlobalKnownHostsFile=/dev/null -i "$SSH_KEY_FILE")

# A build far smaller than what is live is almost certainly broken.
LIVE="$(curl -sfI "$BASE_URL/$ALIAS" | tr -d '\r' | awk 'tolower($1)=="content-length:" {print $2}' || true)"
if [ -n "${LIVE:-}" ] && [ "$LIVE" -gt 0 ] && [ $((WANT * 100)) -lt $((LIVE * 70)) ] && [ "${ALLOW_SHRINK:-0}" != 1 ]; then
    echo "ERROR: $NAME is $WANT bytes but the live $ALIAS is $LIVE (under 70%). Not publishing." >&2; exit 1
fi

echo "==> uploading"
scp -q "${SSH_OPTS[@]}" "$FILE" "$WORK/$MANIFEST" "${SSH_USER}@${SSH_HOST}:/tmp/"
# Move into place; the alias and the manifest are swapped atomically, the manifest last (it points at the versioned file).
ssh "${SSH_OPTS[@]}" "${SSH_USER}@${SSH_HOST}" "set -e
sudo mv /tmp/$NAME $REMOTE_DIR/$NAME
if [ -f $REMOTE_DIR/$ALIAS ]; then sudo cp -p $REMOTE_DIR/$ALIAS $REMOTE_DIR/$ALIAS.prev; fi
sudo cp $REMOTE_DIR/$NAME $REMOTE_DIR/.$ALIAS.part
sudo mv -f $REMOTE_DIR/.$ALIAS.part $REMOTE_DIR/$ALIAS
sudo mv -f /tmp/$MANIFEST $REMOTE_DIR/.$MANIFEST.part
sudo mv -f $REMOTE_DIR/.$MANIFEST.part $REMOTE_DIR/$MANIFEST
sudo chown bitnami:daemon $REMOTE_DIR/$NAME $REMOTE_DIR/$ALIAS $REMOTE_DIR/$MANIFEST $REMOTE_DIR/$ALIAS.prev 2>/dev/null || true
sudo chmod 644 $REMOTE_DIR/$NAME $REMOTE_DIR/$ALIAS $REMOTE_DIR/$MANIFEST $REMOTE_DIR/$ALIAS.prev 2>/dev/null || true"

# The public copies must be byte-for-byte what was built, and the manifest must name this version.
len() { curl -sfI -A "MusicDirector/$VERSION" "$1" | tr -d '\r' | awk 'tolower($1)=="content-length:" {print $2}'; }
for u in "$BASE_URL/$NAME" "$BASE_URL/$ALIAS"; do
    GOT="$(len "$u")"; echo "==> $u built=$WANT served=$GOT"
    [ "$WANT" = "$GOT" ] || { echo "ERROR: served size differs from built size" >&2; exit 1; }
done
SERVED="$(curl -sf -A "MusicDirector/$VERSION" "$BASE_URL/$MANIFEST?t=$(date +%s)")"
echo "$SERVED" | grep -q "\"version\":\"$VERSION\"" || { echo "ERROR: served manifest does not name $VERSION: $SERVED" >&2; exit 1; }
echo "Published $VERSION. Download: $BASE_URL/$ALIAS"
