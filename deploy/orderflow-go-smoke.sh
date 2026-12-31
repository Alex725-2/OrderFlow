#!/usr/bin/env bash
set -euo pipefail

usage() {
  echo 'Usage: bash deploy/orderflow-go-smoke.sh BASE_URL on|off [--require-redis] [--demo]' >&2
  exit 2
}

[[ $# -ge 2 ]] || usage
base=${1%/}
case "$base" in http://?*|https://?*) ;; *) usage ;; esac
case "$2" in on) expected_go=true ;; off) expected_go=false ;; *) usage ;; esac
shift 2
demo=false
require_redis=false
for argument in "$@"; do
  case "$argument" in
    --demo) demo=true ;;
    --require-redis) require_redis=true ;;
    *) usage ;;
  esac
done

for tool in curl jq; do
  if ! command -v "$tool" >/dev/null; then
    echo "Required command: $tool" >&2
    exit 2
  fi
done

request() {
  curl --silent --show-error --fail --connect-timeout 4 --max-time 8 "$@"
}

for path in / /redis /payments /architecture /diagnostics /comparison /health/live /health/ready; do
  request -o /dev/null "$base$path"
done

request "$base/api/payments/capabilities" | jq -e --argjson enabled "$expected_go" '.goEnabled == $enabled' >/dev/null
request "$base/api/diagnostics" | jq -e --argjson redis "$require_redis" '
  (.checkedAt | type == "string") and
  .api.live == true and .api.ready == true and
  .worker.live == true and .worker.ready == true and
  .go.live == true and .go.ready == true and
  .postgres == true and .rabbitMq == true and
  (if $redis then .redis == true else true end)
' >/dev/null

cancel_url="$base/api/payments/demo-orders/00000000-0000-4000-8000-000000000001/cancel"
status=$(curl --silent --show-error --connect-timeout 4 --max-time 8 -o /dev/null -w '%{http_code}' "$cancel_url")
[[ "$status" == 404 ]]
echo 'Read-only smoke checks passed.'

if [[ "$demo" != true ]]; then
  exit 0
fi

product=$(request "$base/api/products" | jq -er '.[0].id | select(type == "string" and length > 0)')

submit() {
  local endpoint=$1 scenario=$2 key body
  read -r key < /proc/sys/kernel/random/uuid
  body=$(jq -cn --arg product "$product" --arg scenario "$scenario" \
    '{customerName:"Проверка релиза",productId:$product,quantity:1,scenario:$scenario}')
  request -X POST -H 'Content-Type: application/json' -H "Idempotency-Key: $key" \
    --data "$body" "$base$endpoint"
}

wait_order() {
  local id=$1 route=$2 deadline=$((SECONDS + 45)) order status
  while (( SECONDS < deadline )); do
    order=$(request "$base/api/orders/$id")
    status=$(jq -er --arg route "$route" 'select(.paymentRoute == $route) | .status' <<< "$order")
    case "$status" in
      Completed) printf '%s\n' "$order"; return ;;
      Failed) echo "Order $id failed" >&2; return 1 ;;
    esac
    sleep 3
  done
  echo "Order $id did not complete" >&2
  return 1
}

legacy_id=$(submit /api/orders Normal | jq -er '.id')
wait_order "$legacy_id" DotNet | jq -e '.paymentAttempts == 1' >/dev/null
echo "Legacy demo order completed: $legacy_id"

if [[ "$expected_go" == true ]]; then
  go_id=$(submit /api/payments/demo-orders TransientFailure | jq -er '.orderId')
  wait_order "$go_id" Go >/dev/null
  request "$base/api/payments/demo-orders/$go_id/payment" | jq -e --arg id "$go_id" '
    .availability == "available" and .route.orderId == $id and .route.state == "Completed" and
    .payment.state == "Succeeded" and .payment.attempts > 1 and
    any(.payment.history[]; .kind == "attempt_failed")
  ' >/dev/null
  echo "Go demo order recovered after a temporary error: $go_id"
fi
