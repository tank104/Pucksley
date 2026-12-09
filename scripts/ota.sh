#!/usr/bin/env bash
# Sends new firmware to a puck over Wi-Fi, through the hub: the puck fetches the image from the hub,
# restarts into it, and keeps it once the hub welcomes it again (it goes back to the old firmware
# otherwise). Answers once the puck is running it.
#
#   ./scripts/ota.sh                     # firmware/build/pucksley.bin to the one puck on Wi-Fi
#   ./scripts/ota.sh Kitchen             # to the puck with that name (or device name, or id)
#   ./scripts/ota.sh Kitchen other.bin   # another image
#
# The hub is http://127.0.0.1:8765 unless PUCKSLEY_HUB says otherwise; a hub on another machine also
# needs its admin key in PUCKSLEY_KEY.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
hub="${PUCKSLEY_HUB:-http://127.0.0.1:8765}"
hub="${hub%/}"
want="${1:-}"
image="${2:-$root/firmware/build/pucksley.bin}"
[[ -f "$image" ]] || { echo "No firmware at $image: build it first (cd firmware && idf.py build)." >&2; exit 1; }
key=()
[[ -n "${PUCKSLEY_KEY:-}" ]] && key=(-H "X-Puck-Key: $PUCKSLEY_KEY")

status="$(curl -fsS --max-time 10 "${key[@]}" "$hub/api/status")" || { echo "Can't reach the hub at $hub." >&2; exit 1; }
id="$(WANT="$want" python3 -c '
import json, os, sys
want = os.environ["WANT"].strip().lower()
pucks = [p for p in json.load(sys.stdin).get("pucks", []) if p.get("connected") and "wifi" in (p.get("transports") or [])]
if want:
    pucks = [p for p in pucks if want in (str(p.get("id", "")).lower(), str(p.get("name", "")).lower(), str(p.get("deviceName", "")).lower())]
if len(pucks) == 1:
    print(pucks[0]["id"])
else:
    names = ", ".join(p.get("name") or p.get("id") for p in pucks) or "none"
    print(("No puck called that on Wi-Fi" if want else "Name the puck: more than one is on Wi-Fi" if pucks else "No puck is on Wi-Fi") + f" (on Wi-Fi: {names}).", file=sys.stderr)
    sys.exit(1)
' <<<"$status")" || exit 1

echo "Sending $(basename "$image") ($(stat -c %s "$image") bytes) to puck $id through $hub..."
answer="$(curl -sS --max-time 420 "${key[@]}" -H 'X-Puck-Ui: 1' -H 'Content-Type: application/octet-stream' \
  --data-binary @"$image" "$hub/api/pucks/$id/firmware")"
python3 -c '
import json, sys
a = json.loads(sys.argv[1] or "{}")
print(a.get("message") or a.get("error") or sys.argv[1])
sys.exit(0 if a.get("ok") else 1)
' "$answer"
