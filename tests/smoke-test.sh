#!/usr/bin/env bash
# Publishes Warden like in production, starts it and checks that it really monitors something and shows it in the dashboard.
# The only pair checks Warden itself, so this test neither starts nor stops anything else.
# There is no mail server, so Warden also has to report this. Finally, Warden is restarted and must still know its history.
# It works on Windows (Git Bash) and Linux.
#
# Usage: bash tests/smoke-test.sh [port]

set -euo pipefail

url="http://127.0.0.1:${1:-5987}"
repository=$(cd "$(dirname "$0")/.." && pwd)
folder=$(mktemp -d)
process=""

stop_warden() {
    if [ -n "$process" ]; then
        kill "$process" 2> /dev/null || true # Only the process that was started below
        wait "$process" 2> /dev/null || true
        process=""
    fi
}

cleanup() {
    stop_warden
    rm -rf "$folder"
}
trap cleanup EXIT

fail() {
    echo "FAILED: $1"
    echo "Output of Warden:"
    cat "$folder/output.log"
    exit 1
}

dotnet publish "$repository/src/Warden/Warden.csproj" -c Release --use-current-runtime --self-contained false -o "$folder/app" -nologo -v quiet

cat > "$folder/app/appsettings.json" << EOF
{
  "MonitorSettings": {
    "Smtp": { "Host": "127.0.0.1", "Port": 9, "FromEmail": "warden@localhost", "ToEmail": "admin@localhost" },
    "MonitorPairs": [
      {
        "Name": "Warden",
        "Main": { "Type": "Ping", "HealthCheckUrl": "$url/health/live" },
        "Fallback": { "Type": "None" },
        "HealthCheckIntervalSeconds": 1,
        "FailureThreshold": 60
      }
    ]
  }
}
EOF

# Like a Windows service, Warden does not start in its own folder.
start_warden() {
    ASPNETCORE_URLS="$url" "$folder/app/Warden" >> "$folder/output.log" 2>&1 &
    process=$!
}
start_warden

# Waits until an answer of Warden contains the expected text. Usage: wait_for <path> <text>
wait_for() {
    local answer=""
    for _ in $(seq 60); do
        kill -0 "$process" 2> /dev/null || fail "Warden has ended."
        answer=$(curl -s --max-time 5 -w ' %{http_code}' "$url$1" || true)
        if [[ "$answer" == *"$2"* ]]; then
            echo "OK: $1 = $answer"
            return
        fi
        sleep 1
    done
    fail "$1 does not contain '$2' after 60 seconds: $answer"
}

wait_for /api/v1/pairs '"pairName":"Warden","state":"Healthy"'
wait_for /health/ready '{"status":"Healthy","problem":null} 200'
wait_for /health '{"status":"Degraded","problem":"No emails can be sent: '
# Warden may check itself before its web server is ready. Then the pair changes from Startup to Degraded and only then to Healthy.
wait_for /api/v1/pairs/Warden/history '"from":"Startup","to":'
wait_for /api/v1/pairs/Warden/history '"to":"Healthy","reason":"The main service is '
wait_for / 'Monitored pairs'
wait_for /dashboard.css '.state-healthy'

# The pair from appsettings.json is now saved with the other data. From now on, it is managed in the dashboard.
grep -q '"Name": "Warden"' "$folder/app/data/pairs.json" || fail "data/pairs.json does not contain the pair."

# The history is saved after a second. On Windows, "kill" then ends Warden at once, like a crash. On Linux, Warden ends normally.
for _ in $(seq 10); do
    grep -q '"to":"Healthy"' "$folder/app/data/history.jsonl" 2> /dev/null && break
    sleep 1
done
stop_warden
start_warden
# The history shows the time without monitoring as Startup. After a crash, Warden only adds this change after the restart.
case "$(uname -s)" in
    MINGW* | MSYS* | CYGWIN*) stopped='Warden did not record its stop' ;;
    *) stopped='Warden has been stopped.' ;;
esac
wait_for /api/v1/pairs/Warden/history "\"from\":\"Healthy\",\"to\":\"Startup\",\"reason\":\"$stopped"
wait_for /api/v1/pairs '"pairName":"Warden","state":"Healthy"'
