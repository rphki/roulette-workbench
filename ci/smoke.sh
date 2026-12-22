#!/usr/bin/env bash
# ci/smoke.sh · Runs the Workbench against a fresh Roulette clone. On Windows, use Git Bash.
#
#   1. Start all services, stop them, and check that the ports are free.
#   2. Restart the Workbench. The services keep running and can still be stopped.
#   3. Take a ticket from the spec to the merge, with a stand-in for claude and semgrep.
#   4. Let a triage write a ticket. It must not contain paths of this machine.
#
# Needs git, jq, curl, the .NET SDK, and free ports 5100 to 5104.
# ROULETTE_SOURCE can name another Roulette repo to clone.
set -euo pipefail
cd "$(dirname "$0")/.."
root="$PWD"
work="$(mktemp -d)"
url=http://localhost:5100
workbench=

fail() {
  echo "FAILED: $1"
  tail -n 40 "$work"/workbench*.log 2>/dev/null || true
  tail -n 25 "$root"/runtime/services/*.log "$root"/runtime/mrs/CS-99/*.log 2>/dev/null || true
  exit 1
}

# wait_for <seconds> <what> <command...>
wait_for() {
  local end=$((SECONDS + $1)) what="$2"
  shift 2
  until "$@" 2>/dev/null; do
    [ "$SECONDS" -lt "$end" ] || fail "$what"
    sleep 1
  done
  echo "ok: $what"
}

start_workbench() {
  (cd src/Workbench && exec dotnet bin/Debug/net10.0/Workbench.dll --urls "$url") >> "$work/workbench.log" 2>&1 &
  workbench=$!
  wait_for 30 "the Workbench answers" curl -sf -o /dev/null "$url/health"
}

# End only the Workbench. In Git Bash, kill would also end the services it started.
stop_workbench() {
  if command -v taskkill > /dev/null; then
    taskkill //F //PID "$(netstat -ano | awk '$2 ~ /:5100$/ && $3 ~ /:0$/ { print $5; exit }')" > /dev/null || true
  else
    kill "$workbench" 2>/dev/null || true
  fi
  wait "$workbench" 2>/dev/null || true
  workbench=
}

cleanup() {
  [ -z "$workbench" ] || curl -s -o /dev/null -X POST "$url/api/services/stop-all" || true
  [ -z "$workbench" ] || stop_workbench
}
trap cleanup EXIT

all_healthy() { curl -sf "$url/api/services" | jq -e 'length > 0 and all(.[]; .healthy)' > /dev/null; }
all_stopped() { curl -sf "$url/api/services" | jq -e 'length > 0 and all(.[]; .state == "stopped")' > /dev/null; }
post() { curl -sf -o /dev/null -X POST "$url$1" || fail "POST $1"; }
mr() { curl -sf "$url/api/mrs" | jq -r ".[] | select(.id == \"CS-99\") | $1"; }
mr_settled() { case "$(mr .status)" in ready|failed) ;; *) return 1 ;; esac; }
mr_gone() { [ -z "$(mr .status)" ]; }

if curl -s -o /dev/null "$url"; then echo "Port 5100 is in use."; exit 1; fi

echo "== prepare"
git clone -q "${ROULETTE_SOURCE:-https://github.com/rphki/roulette.git}" "$work/roulette"
git -C "$work/roulette" config user.name "Smoke test"
git -C "$work/roulette" config user.email "smoke@example.invalid"
dotnet build --nologo -v quiet
dotnet build --nologo -v quiet ci/fake-tool.cs -o "$work/bin"
suffix=
[ ! -f "$work/bin/fake-tool.exe" ] || suffix=.exe
for tool in claude semgrep; do cp "$work/bin/fake-tool$suffix" "$work/bin/$tool$suffix"; done
export PATH="$work/bin:$PATH"
native() { if command -v cygpath > /dev/null; then cygpath -w "$1"; else echo "$1"; fi; }
export Roulette__RepoPath="$(native "$work/roulette")"
export Roulette__WorktreesPath="$(native "$work/worktrees")"

echo "== services"
start_workbench
post /api/services/start-all
wait_for 180 "all services are healthy" all_healthy
post /api/services/stop-all
wait_for 20 "all services are stopped" all_stopped

echo "== services survive a Workbench restart"
post /api/services/start-all
wait_for 120 "all services are healthy again" all_healthy
stop_workbench
sleep 3
for port in 5101 5102 5103 5104; do
  curl -sf -o /dev/null "http://localhost:$port/health" || fail "port $port answers without the Workbench"
done
echo "ok: the services run without the Workbench"
start_workbench
wait_for 20 "the restarted Workbench shows them as running" all_healthy
post /api/services/stop-all
wait_for 20 "the restarted Workbench stops them" all_stopped

echo "== ticket"
printf '# CS-99 · Smoke test\n\n## Change\n\nAdd smoke.txt.\n\n## Acceptance\n\nThe file exists.\n' \
  > "$work/roulette/change-specs/CS-99.md"
post /api/specs/CS-99/approve
post /api/specs/CS-99/implement
wait_for 240 "the checks have finished" mr_settled
mr '.pipeline[] | "   \(.name): \(.status) \(.detail)"'
[ "$(mr .status)" = ready ] || fail "all checks are green"
post /api/mrs/CS-99/approve
wait_for 60 "the merge request is closed" mr_gone
[ -f "$work/roulette/smoke.txt" ] || fail "the change is on main"
[ ! -e "$work/worktrees/CS-99" ] || fail "the worktree is removed"
[ -z "$(git -C "$work/roulette" branch --list 'mr/*')" ] || fail "the branch is removed"
echo "ok: the change is on main, worktree and branch are gone"

echo "== triage"
run_done() { curl -sf "$url/api/runs/$1" | jq -e '.status != "running"' > /dev/null; }
scan="$(curl -sf -X POST "$url/api/scans/semgrep" | jq -r .id)"
wait_for 30 "the scan has finished" run_done "$scan"
triage="$(curl -sf -X POST "$url/api/scans/semgrep/triage" | jq -r .id)"
wait_for 60 "the triage has finished" run_done "$triage"
ticket="$(grep -l "Semgrep report: .$scan" "$work"/roulette/change-specs/FIX-*.md)" || fail "the ticket names the scan run"
grep -q "Seen in runtime.*report.json and README.md:1" "$ticket" || { cat "$ticket"; fail "the ticket has no local paths"; }
echo "ok: the ticket names the scan run and has no local paths"

echo "== smoke test passed"
