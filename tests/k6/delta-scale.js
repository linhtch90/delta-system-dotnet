import http from 'k6/http';
import { check, sleep } from 'k6';
import { Counter, Trend } from 'k6/metrics';

const gatewayUrl = __ENV.GATEWAY_URL || 'http://localhost:8080';
const totalRequests = Number(__ENV.REQUESTS || 10000);
const concurrency = Number(__ENV.CONCURRENCY || 64);
const tenantId = __ENV.TENANT_ID || 'tenant-load-1';

const rejected = new Counter('delta_rejected_requests');
const latency = new Trend('delta_request_duration', true);

export const options = {
  scenarios: {
    delta_fast_path: {
      executor: 'shared-iterations',
      vus: concurrency,
      iterations: totalRequests,
      maxDuration: '10m',
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    http_req_duration: ['p(95)<250', 'p(99)<500'],
  },
};

export default function () {
  const id = `${__VU}-${__ITER}-${Date.now()}`;
  const payload = JSON.stringify({
    accountId: `acc-${id}`,
    counterpartyId: 'merchant-global',
    amount: 49.99,
    currency: 'USD',
    region: 'US-EAST',
    deviceFingerprint: 'fp-verified-device',
  });
  const params = {
    headers: {
      'Content-Type': 'application/json',
      'X-Tenant-Id': tenantId,
      'X-Correlation-Id': `k6-${id}`,
      'Idempotency-Key': `k6-idem-${id}`,
    },
    timeout: '10s',
  };

  const response = http.post(`${gatewayUrl}/api/v1/transactions`, payload, params);
  latency.add(response.timings.duration);
  if (response.status === 429) {
    rejected.add(1);
  }
  check(response, {
    'accepted or replayed': (r) => r.status === 202 || r.status === 200,
  });
  sleep(0.01);
}
