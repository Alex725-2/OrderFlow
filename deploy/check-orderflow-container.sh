#!/usr/bin/env bash
set -euo pipefail

: "${RUNNER_TEMP:?Run on an isolated Linux CI runner}"
[[ "${COMPOSE_PROJECT_NAME:-}" == payments-check-* ]]
base=http://127.0.0.1:5080

request() {
  curl --silent --show-error --fail --connect-timeout 4 --max-time 8 "$@"
}

product=$(request "$base/api/products" | jq -er '.[0].id | select(type == "string" and length > 0)')
verify_order() {
  local scenario=$1 expected_order=$2 expected_payment=$3
  local key body id deadline order state payment status
  read -r key < /proc/sys/kernel/random/uuid
  body=$(jq -cn --arg product "$product" --arg scenario "$scenario" \
    '{customerName:"Выпуск CI",productId:$product,quantity:1,scenario:$scenario}')
  id=$(request -H 'Content-Type: application/json' -H "Idempotency-Key: $key" \
    --data "$body" "$base/api/payments/demo-orders" | jq -er .orderId)

  deadline=$((SECONDS + 45))
  while (( SECONDS < deadline )); do
    order=$(request "$base/api/orders/$id")
    state=$(jq -er 'select(.paymentRoute == "Go") | .status' <<< "$order")
    case "$state" in
      Completed|Failed) break ;;
    esac
    sleep 2
  done
  jq -e --arg state "$expected_order" '.status == $state and .paymentAttempts == 1' <<< "$order" >/dev/null
  payment=$(request "$base/api/payments/demo-orders/$id/payment")
  jq -e --arg state "$expected_payment" \
    '.availability == "available" and .payment.state == $state and .payment.attempts == 1' <<< "$payment" >/dev/null

  status=$(curl --silent --show-error --connect-timeout 4 --max-time 8 -o /dev/null -w '%{http_code}' \
    -X POST "$base/api/payments/demo-orders/$id/cancel")
  [[ "$status" == 404 || "$status" == 405 ]]
  echo "Scenario $scenario: order=$expected_order, gRPC payment=$expected_payment, public cancellation HTTP $status"
}

verify_order Normal Completed Succeeded
verify_order TerminalFailure Failed Declined

limited=false
for (( attempt=1; attempt<=12; attempt++ )); do
  status=$(curl --silent --show-error --connect-timeout 4 --max-time 8 -o /dev/null -w '%{http_code}' \
    -H 'Content-Type: application/json' --data '{}' "$base/api/payments/demo-orders")
  case "$status" in
    400) ;;
    429) limited=true; break ;;
    *) echo "Unexpected status $status from Go creation rate-limit probe" >&2; exit 1 ;;
  esac
done
[[ "$limited" == true ]]
echo 'Go creation endpoint enforces the request rate limit (HTTP 429).'
