#!/usr/bin/env bash
# Plays the demo automatically, with real containers: The main server fails, the fallback takes over,
# and Warden returns to the main server. It also checks the emails and the dashboard.
# If the demo is already running, it starts again. At the end, all containers of the demo are removed.
#
# Usage: bash demo/test.sh

set -euo pipefail

cd "$(dirname "$0")"

cleanup() {
    local result=$?
    [ $result -eq 0 ] || docker compose logs warden || true
    docker compose down || true
    exit $result
}
trap cleanup EXIT

# Who answers the users: main, fallback or nothing
shop() {
    curl -sf --max-time 5 http://127.0.0.1:8090/shop || true
}

state() {
    curl -sf --max-time 5 http://127.0.0.1:8090/warden | grep -o '"state":"[^"]*"' | cut -d '"' -f 4 || true
}

newest_email() {
    curl -sf --max-time 5 http://127.0.0.1:8091/api/v1/messages | grep -o '"Subject":"[^"]*"' | head -n 1 | cut -d '"' -f 4 || true
}

fallback_container() {
    docker inspect --format '{{.State.Status}}' warden-demo-fallback || true
}

# The dashboard updates itself only with the script of Blazor, so its page alone is not enough
dashboard() {
    local page script
    page=$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 http://127.0.0.1:8092/ || true)
    script=$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 http://127.0.0.1:8092/_framework/blazor.web.js || true)
    echo "page $page, script $script"
}

# Usage: wait_for <seconds> <expected text> <command>
wait_for() {
    local actual="" start=$SECONDS
    while (( SECONDS - start < $1 )); do
        actual=$($3)
        if [ "$actual" = "$2" ]; then
            echo "OK: $3 = $2 (after $(( SECONDS - start )) s)"
            return
        fi
        sleep 0.5
    done
    echo "FAILED: $3 is '$actual' after $1 seconds, but it should be '$2'."
    exit 1
}

docker compose down
docker compose up --detach --build

echo "--- Normal operation"
wait_for 60 main shop
wait_for 60 Healthy state
wait_for 5 exited fallback_container
wait_for 5 "page 200, script 200" dashboard

echo "--- The main server fails"
docker kill warden-demo-main
wait_for 30 fallback shop
wait_for 15 FallbackActive state
wait_for 15 "[Warden] Shop: MAIN SERVICE CRASHED" newest_email

echo "--- Warden returns to the main server"
wait_for 60 main shop
wait_for 30 Healthy state
wait_for 15 exited fallback_container
wait_for 15 "[Warden] Shop: SERVICE RECOVERED" newest_email
wait_for 5 main shop

echo "OK: The demo works."
