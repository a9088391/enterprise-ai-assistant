import assert from 'node:assert/strict';
import { test } from 'node:test';
import { getGeminiSetup, retryGeminiSetup } from '../src/setup-api.ts';

function mockFetch(t, handler) {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = handler;
  t.after(() => { globalThis.fetch = originalFetch; });
}

test('startup reads safe status without credentials or provider submission', async (t) => {
  const signal = new AbortController().signal;
  mockFetch(t, async (input, init) => {
    assert.equal(input, '/api/setup/gemini');
    assert.equal(init.method, 'GET');
    assert.equal(init.cache, 'no-store');
    assert.equal(init.credentials, 'same-origin');
    assert.equal(init.signal, signal);
    assert.equal(init.body, undefined);
    return Response.json({ state: 'checking' });
  });
  assert.deepEqual(await getGeminiSetup(signal), { state: 'checking' });
});

test('explicit retry posts only an empty JSON object and accepts blocked cooldown state', async (t) => {
  mockFetch(t, async (input, init) => {
    assert.equal(input, '/api/setup/gemini');
    assert.equal(init.method, 'POST');
    assert.equal(init.cache, 'no-store');
    assert.equal(init.headers['Content-Type'], 'application/json');
    assert.equal(init.body, '{}');
    return Response.json({ state: 'blocked', code: 'retry_cooldown', message: '請稍後再試。' });
  });
  assert.deepEqual(await retryGeminiSetup(), { state: 'blocked', code: 'retry_cooldown', message: '請稍後再試。' });
});

test('only contract states and string metadata can unlock setup', async (t) => {
  let body;
  mockFetch(t, async () => Response.json(body));
  for (body of [null, {}, { state: 'READY' }, { state: 'ready', code: 42 }, { state: 'ready', message: {} }]) {
    await assert.rejects(getGeminiSetup(), /目前無法確認 Gemini 狀態，請稍後重新驗證。/);
  }
  body = { state: 'ready' };
  assert.deepEqual(await getGeminiSetup(), body);
});

test('HTTP and invalid JSON failures never expose response diagnostics or trigger retries', async (t) => {
  let requests = 0;
  mockFetch(t, async () => {
    requests += 1;
    return new Response('private diagnostic', { status: requests === 1 ? 503 : 200 });
  });
  await assert.rejects(getGeminiSetup(), /目前無法確認 Gemini 狀態，請稍後重新驗證。/);
  await assert.rejects(retryGeminiSetup(), /目前無法確認 Gemini 狀態，請稍後重新驗證。/);
  assert.equal(requests, 2);
});

test('network failures propagate once for the caller to show safe recovery', async (t) => {
  let requests = 0;
  mockFetch(t, async () => { requests += 1; throw new TypeError('offline'); });
  await assert.rejects(getGeminiSetup(), TypeError);
  assert.equal(requests, 1);
});

test('backend ready and checking snapshots accept null optional metadata', async (t) => {
  let state = 'ready';
  mockFetch(t, async () => Response.json({ state, code: null, message: null }));
  assert.deepEqual(await getGeminiSetup(), { state: 'ready' });
  state = 'checking';
  assert.deepEqual(await getGeminiSetup(), { state: 'checking' });
});

test('locked page renders backend failure guidance and reserves recreate help for configuration failures', async () => {
  const { readFileSync } = await import('node:fs');
  const { compile, createSSRApp } = await import('vue');
  const { renderToString } = await import('vue/server-renderer');
  const source = readFileSync(new URL('../src/App.vue', import.meta.url), 'utf8');
  const template = source.split('<template>')[1].split('</template>')[0];
  const render = compile(template);
  const cases = [
    ['gemini_key_missing', '後端尚未設定 GEMINI_API_KEY。設定後請重新建立容器或重新啟動後端。', '請在後端設定 GEMINI_API_KEY', true],
    ['gemini_configuration_invalid', '後端 Gemini 金鑰或模型設定格式無效。修正後請重新建立容器或重新啟動後端。', null, true],
    ['gemini_access_denied', 'Gemini 金鑰、存取權限或模型無法使用。請檢查後端設定。', null, false],
    ['gemini_rate_limited', 'Gemini 配額不足或請求過於頻繁，請稍後重試。', null, false],
    ['gemini_unavailable', 'Gemini 暫時無法連線或服務忙碌，請稍後重試。', null, false],
    ['gemini_invalid_response', 'Gemini 驗證回應無效，請稍後重試。', null, false],
    ['gemini_timeout', 'Gemini 驗證逾時，請稍後重試。', null, false],
  ];
  for (const [code, message, expected, configurationHelp] of cases) {
    const html = await renderToString(createSSRApp({
      render,
      setup: () => ({ setup: { state: 'blocked', code, message }, setupFeedback: '', isSetupPending: false, checkSetup() {} }),
    }));
    assert.ok(html.includes(expected ?? message), code);
    assert.equal(html.includes('請依 README 設定'), configurationHelp, code);
    assert.ok(html.includes('重新驗證'), code);
  }
  const fallback = '目前無法確認 Gemini 狀態，請稍後重新驗證。';
  const html = await renderToString(createSSRApp({
    render,
    setup: () => ({ setup: { state: 'blocked' }, setupFeedback: fallback, isSetupPending: false, checkSetup() {} }),
  }));
  assert.ok(html.includes(`role="alert">${fallback}`));
  assert.equal(html.includes('請依 README 設定'), false);
});
