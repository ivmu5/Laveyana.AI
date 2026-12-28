#!/usr/bin/env bash
set -euo pipefail

# Opt-in local test. Install signed APKs and explicitly configure/start/stop the host first.
if [[ $# != 2 ]]; then
  echo "Usage: $0 HOST_SHA256_PIN {stopped|allowed|denied|wrong-pin|absent|host-death|client-death|attachments|attachments-denied}" >&2
  exit 2
fi
pin="${1//:/}"
if [[ ! "$pin" =~ ^[[:xdigit:]]{64}$ ]]; then echo "Expected a SHA-256 certificate pin." >&2; exit 2; fi
mode="$2"
client=com.laveyana.ai.diagnostic
host=com.laveyana.ai
activity=com.laveyana.ai.diagnostic.MainActivity
tag=LaveyanaAiDiagnostic
case "$mode" in
  stopped) scenario=expect-Unavailable ;;
  allowed) scenario=suite ;;
  denied) client=com.laveyana.ai.diagnostic.denied; scenario=expect-AccessDenied ;;
  wrong-pin) scenario=expect-AccessDenied; pin="$(printf '%064d' 0)" ;;
  absent) scenario=expect-NotInstalled ;;
  host-death) scenario=wait ;;
  client-death) scenario=wait-slots ;;
  attachments|attachments-denied) scenario="$mode" ;;
  *) echo "Unknown device test mode." >&2; exit 2 ;;
esac
adb wait-for-device
start() {
  run_id="device-$(date +%s)-$RANDOM"
  adb shell am force-stop "$client" >/dev/null
  adb shell am start -n "$client/$activity" --es hostPin "$pin" --es scenario "$scenario" --es runId "$run_id" >/dev/null
}
wait_for() {
  local pattern="$1" limit="$2" logs
  for ((i=0;i<limit;i++)); do
    logs="$(adb logcat -d -s "$tag:I" '*:S' | grep -F "$run_id|" || true)"
    if grep -Fq "$run_id|UNEXPECTED FALLBACK" <<<"$logs"; then printf '%s\n' "$logs" >&2; return 1; fi
    if grep -Fq "$run_id|$pattern" <<<"$logs"; then printf '%s\n' "$logs"; return 0; fi
    if grep -Fq "$run_id|FAIL" <<<"$logs"; then printf '%s\n' "$logs" >&2; return 1; fi
    sleep 1
  done
  echo "Timed out waiting for $pattern" >&2
  return 1
}
start
case "$mode" in
  host-death)
    wait_for WAITING 20
    adb shell am force-stop "$host"
    wait_for "FAIL wait" 30
    echo "Host interruption did not produce successful completion. Restart the host manually."
    ;;
  client-death)
    wait_for "WAITING 2" 20
    adb shell am force-stop "$client"
    # The next suite must work without waiting for the abandoned provider's 30-second fixture delay.
    scenario=suite
    start
    wait_for "PASS suite" 20
    ;;
  *) wait_for "PASS $scenario" 60 ;;
esac
