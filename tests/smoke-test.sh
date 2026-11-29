#!/usr/bin/env bash
# Publishes Warden like in production, starts it and checks that it really monitors something.
# The only pair checks Warden itself, so this test neither starts nor stops anything else.
# It works on Windows (Git Bash) and Linux.
#
# Usage: bash tests/smoke-test.sh [port]

set -euo pipefail

url="http://127.0.0.1:${1:-5987}"
repository=$(cd "$(dirname "$0")/.." && pwd)
folder=$(mktemp -d)
process=""

cleanup() {
    if [ -n "$process" ]; then
        kill "$process" 2> /dev/null || true # Only the process that was started below
        wait "$process" 2> /dev/null || true
    fi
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
    "Smtp": { "Host": "localhost", "Port": 1025, "FromEmail": "warden@localhost", "ToEmail": "admin@localhost" },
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
ASPNETCORE_URLS="$url" "$folder/app/Warden" > "$folder/output.log" 2>&1 &
process=$!

pairs=""
for _ in $(seq 60); do
    kill -0 "$process" 2> /dev/null || fail "Warden has ended."
    pairs=$(curl -s --max-time 5 "$url/api/v1/pairs" || true)
    [[ "$pairs" == *'"state":"Healthy"'* ]] && break
    sleep 1
done
[[ "$pairs" == *'"pairName":"Warden","state":"Healthy"'* ]] || fail "The pair is not healthy after 60 seconds: $pairs"

health=$(curl -s --max-time 5 -w ' %{http_code}' "$url/health")
[[ "$health" == '{"status":"Healthy"'*' 200' ]] || fail "/health does not report Healthy: $health"

echo "OK: The published Warden starts, monitors its pair and reports: $health"
