#!/usr/bin/env bash
set -euo pipefail

# Delta System load/smoke benchmark driver.
# Usage:
#   ./tests/load-test.sh                 # defaults: 10k requests against gateway :8080
#   REQUESTS=1000 ./tests/load-test.sh
#   GATEWAY_URL=http://localhost:8080 K6=true ./tests/load-test.sh

GATEWAY_URL="${GATEWAY_URL:-http://localhost:8080}"
REQUESTS="${REQUESTS:-10000}"
CONCURRENCY="${CONCURRENCY:-64}"
TENANT_ID="${TENANT_ID:-tenant-load-1}"

if [[ "${K6:-false}" == "true" ]] && command -v k6 >/dev/null 2>&1; then
  exec k6 run \
    -e GATEWAY_URL="${GATEWAY_URL}" \
    -e REQUESTS="${REQUESTS}" \
    -e CONCURRENCY="${CONCURRENCY}" \
    -e TENANT_ID="${TENANT_ID}" \
    "$(dirname "$0")/k6/delta-scale.js"
fi

command -v curl >/dev/null || { echo "curl is required" >&2; exit 1; }

tmp_dir="$(mktemp -d)"
trap 'rm -rf "${tmp_dir}"' EXIT

start_ns=$(date +%s%N)
failures=0
intervals=()

worker() {
  local start=$1
  local end=$2
  local idx
  for ((idx = start; idx < end; idx++)); do
    local code
    code=$(curl -sS -o /dev/null -w '%{http_code}' \
      -X POST "${GATEWAY_URL}/api/v1/transactions" \
      -H 'Content-Type: application/json' \
      -H "X-Tenant-Id: ${TENANT_ID}" \
      -H "X-Correlation-Id: load-${idx}" \
      -H "Idempotency-Key: load-idem-${idx}" \
      --data "{\"accountId\":\"acc-load-${idx}\",\"counterpartyId\":\"merchant-global\",\"amount\":49.99,\"currency\":\"USD\",\"region\":\"US-EAST\",\"deviceFingerprint\":\"fp-verified-device\"}" \
      --max-time 10 || echo "000")
    if [[ "${code}" != "202" && "${code}" != "200" ]]; then
      echo "${code}" >> "${tmp_dir}/failures"
    fi
  done
}

chunk=$(( (REQUESTS + CONCURRENCY - 1) / CONCURRENCY ))
for ((c = 0; c < CONCURRENCY; c++)); do
  s=$(( c * chunk ))
  e=$(( s + chunk ))
  (( e > REQUESTS )) && e=${REQUESTS}
  (( s >= e )) && continue
  worker "${s}" "${e}" &
done
wait

failures=$(wc -l < "${tmp_dir}/failures" 2>/dev/null || echo 0)
end_ns=$(date +%s%N)
elapsed_ms=$(( (end_ns - start_ns) / 1000000 ))
(( elapsed_ms < 1 )) && elapsed_ms=1
rps=$(( REQUESTS * 1000 / elapsed_ms ))

echo "Requests: ${REQUESTS}  Concurrency: ${CONCURRENCY}  Failures: ${failures}  Elapsed: ${elapsed_ms}ms  Throughput: ${rps} rps"
[[ "${failures}" -eq 0 ]]
