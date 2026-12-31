#!/usr/bin/env bash
# The compose smoke test CI runs (cloudbuild/ci.yaml) against a running stack, test/e2e/README.md's by default.
# Needs bash, curl and python3.
#
#   scripts/compose-smoke.sh [http://localhost:17880]
set -euo pipefail

base=${1:-http://localhost:17880}

# Fails unless the Python expression <check> is true of the JSON document on stdin (as `data`).
#   json_check <description> <check>
json_check() {
  CHECK=$2 python3 -I -c '
import json, os, sys
data = json.load(sys.stdin)
if not eval(os.environ["CHECK"], {"data": data}):
    sys.exit("FAILED: " + sys.argv[1] + ": " + json.dumps(data)[:2000])
print("ok    " + sys.argv[1])
' "$1"
}

status=$(curl -s -o /dev/null -w '%{http_code}' "$base/health/ready")
[[ "$status" == 404 ]] || { echo "FAILED: /health/ready answered $status, not 404: it is for whoever runs the app"; exit 1; }
echo "ok    the API's own checks aren't public"

config=$(curl -fsS "$base/api/config")
echo "$config"
json_check "sign-in, the account center, instance arxtic" \
  'data["signIn"]["authority"] and data["account"] and data["customization"]["instance"]["id"] == "arxtic"' <<<"$config"

grep -q '<app-root' < <(curl -fsS "$base/")
echo "ok    the SPA"
grep '^License: ' < <(curl -fsS "$base/3rdpartylicenses.txt") >/dev/null || { echo "FAILED: /3rdpartylicenses.txt has no licenses"; exit 1; }
echo "ok    the licenses of the web app's npm dependencies"

# /collab upgrades to the collab service's WebSocket; its internal API is never proxied.
status=$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 \
  -H 'Connection: Upgrade' -H 'Upgrade: websocket' -H 'Sec-WebSocket-Version: 13' \
  -H 'Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==' "$base/collab" || true)
[[ "$status" == 101 ]] || { echo "FAILED: /collab answered $status, not 101"; exit 1; }
echo "ok    /collab upgrades"
grep -q '<app-root' < <(curl -fsS "$base/internal/import")
echo "ok    /internal is the SPA, not the collab service"
# An encoded path nginx normalizes to /collab still reaches only /collab (404 without an upgrade).
status=$(curl -s -o /dev/null -w '%{http_code}' "$base/internal/import%2F..%2F..%2Fcollab")
[[ "$status" == 404 ]] || { echo "FAILED: the encoded path answered $status, not 404"; exit 1; }
echo "ok    encoded paths"

# A large workspaces claim must reach Arxtic through nginx and Kestrel: the dummy bearer gets
# 401, a header that is too large 400 or 431.
big=$(head -c 15000 /dev/zero | tr '\0' 'a')
status=$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $big" "$base/api/workspaces")
[[ "$status" == 401 ]] || { echo "FAILED: the 15 KB Authorization header returned $status, expected 401"; exit 1; }
echo "ok    a 15 KB Authorization header reaches authentication"
echo "compose smoke test passed"
