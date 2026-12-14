import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

// Exercise the actual documented snippet with a synthetic browser and no live HTTP.
const doc = readFileSync(new URL('../docs/stage-only-slot-settlement.md', import.meta.url), 'utf8');
const snippet = doc.match(/```js\r?\n([\s\S]*?)\r?\n```/)[1];
const script = new vm.Script(`(async () => { ${snippet} })()`);
const origin = 'https://sk-cicd-1c-01.erkapharm.ru';
const route = '/api/test-environments/54825511-35c9-4fe5-a51f-d46c00ea8251/observation-closures';
const paths = ['/api/auth/me', '/api/auth/csrf', route];

for (const [scenario, count, error] of [
  ['origin', 0, /Wrong origin/], ['anonymous', 1, /Not signed in/],
  ['csrf', 2, /CSRF: 503/], ['empty', 2, /Missing CSRF token/],
  ['timeout', 3, /timeout/], ['conflict', 3], ['ok', 3],
]) {
  test(`closure runbook: ${scenario}`, async () => {
    const calls = [], logs = [];
    const fetch = async (path, options) => {
      calls.push(path);
      assert.equal(options.credentials, 'same-origin');
      assert.equal(options.redirect, 'error');
      assert.equal(options.cache, 'no-store');
      if (path !== route) {
        assert.equal(options.method ?? 'GET', 'GET');
        if (path === paths[0]) return { ok: scenario !== 'anonymous', status: 401 };
        return { ok: scenario !== 'csrf', status: 503,
          json: async () => ({ token: scenario === 'empty' ? '' : 'synthetic' }) };
      }
      assert.equal(options.method, 'POST');
      assert.equal(options.headers['X-CSRF-TOKEN'], 'synthetic');
      assert.equal(options.headers['Content-Type'], 'application/json');
      assert.deepEqual(JSON.parse(options.body), {
        expectedRestoreIntentId: 'ab6b9adb-e550-47e9-b6c5-eea3a14590e7',
        evidenceReceiptId: '287f09e1-2089-46a6-83bb-a68f6f46fba5',
      });
      if (scenario === 'timeout') throw Error('timeout');
      return { status: scenario === 'conflict' ? 409 : 200 };
    };
    const result = script.runInNewContext({ fetch, location: {
      origin: scenario === 'origin' ? 'https://example.invalid' : origin,
    }, console: { log: (...args) => logs.push(args) } });
    if (error) await assert.rejects(result, error);
    else await result;
    assert.deepEqual(calls, paths.slice(0, count));
    assert.deepEqual(logs, error ? [] : [['Observation closure HTTP', scenario === 'conflict' ? 409 : 200]]);
  });
}
