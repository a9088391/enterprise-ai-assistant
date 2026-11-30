import assert from 'node:assert/strict';
import { test } from 'node:test';
import { AuthApiError, getCurrentIdentity, login, logout } from '../src/auth-api.ts';

const identity = {
  userId: 'server-user-id',
  userName: 'employee-a',
  displayName: 'employee-a',
  department: 'Engineering',
  roles: ['Employee'],
};

function mockFetch(t, handler) {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = handler;
  t.after(() => { globalThis.fetch = originalFetch; });
}

test('login sends only credentials to the same-origin API and returns server identity', async (t) => {
  mockFetch(t, async (input, init) => {
    assert.equal(input, '/api/auth/login');
    assert.equal(init.method, 'POST');
    assert.equal(init.credentials, 'same-origin');
    assert.equal(init.cache, 'no-store');
    assert.equal(init.headers['Content-Type'], 'application/json');
    assert.deepEqual(JSON.parse(init.body), { userName: 'employee-a', password: 'local-fixture-password' });
    return Response.json(identity);
  });

  assert.deepEqual(await login('employee-a', 'local-fixture-password'), identity);
});

test('me reads the current server identity without browser supplied user or role', async (t) => {
  mockFetch(t, async (input, init) => {
    assert.equal(input, '/api/auth/me');
    assert.equal(init.credentials, 'same-origin');
    assert.equal(init.cache, 'no-store');
    assert.equal(init.body, undefined);
    return Response.json(identity);
  });

  assert.deepEqual(await getCurrentIdentity(), identity);
});

test('me treats 401 as an anonymous session', async (t) => {
  mockFetch(t, async () => new Response(null, { status: 401 }));
  assert.equal(await getCurrentIdentity(), null);
});

test('logout posts with the session cookie and accepts already expired sessions', async (t) => {
  const statuses = [204, 401];
  mockFetch(t, async (input, init) => {
    assert.equal(input, '/api/auth/logout');
    assert.equal(init.method, 'POST');
    assert.equal(init.credentials, 'same-origin');
    assert.equal(init.body, undefined);
    return new Response(null, { status: statuses.shift() });
  });
  await logout();
  await logout();
  assert.equal(statuses.length, 0);
});

test('failed login uses a safe error without reflecting server diagnostics or passwords', async (t) => {
  mockFetch(t, async () => Response.json({ message: 'private server diagnostic' }, { status: 401 }));
  await assert.rejects(login('employee-a', 'secret'), (error) => error instanceof AuthApiError
    && error.message === '帳號或密碼不正確，請重新輸入。');
});

test('service failures remain errors rather than anonymous or successful logout', async (t) => {
  mockFetch(t, async () => new Response('private failure', { status: 503 }));
  await assert.rejects(getCurrentIdentity(), AuthApiError);
  await assert.rejects(logout(), AuthApiError);
  await assert.rejects(login('employee-a', 'secret'), AuthApiError);
});

test('malformed identity and invalid JSON cannot become a verified identity', async (t) => {
  const bodies = [
    { ...identity, roles: 'Admin' },
    { ...identity, userId: '' },
    { ...identity, department: null },
    { ...identity, roles: [123] },
    null,
  ];
  let body;
  let invalidJson = false;
  mockFetch(t, async () => invalidJson ? new Response('not JSON', { status: 200 }) : Response.json(body));
  for (body of bodies) {
    await assert.rejects(getCurrentIdentity(), AuthApiError);
    await assert.rejects(login('employee-a', 'secret'), AuthApiError);
  }
  invalidJson = true;
  await assert.rejects(getCurrentIdentity(), AuthApiError);
});

test('network failure remains unknown and is not retried automatically', async (t) => {
  let requests = 0;
  mockFetch(t, async () => {
    requests += 1;
    throw new TypeError('network unavailable');
  });
  await assert.rejects(login('employee-a', 'secret'), TypeError);
  assert.equal(requests, 1);
});


test('all identity operations preserve readiness failures without exposing diagnostics', async (t) => {
  mockFetch(t, async () => Response.json({ code: 'gemini_not_ready', message: 'private diagnostic' }, { status: 503 }));
  for (const request of [() => getCurrentIdentity(), () => login('employee-a', 'secret'), () => logout()]) {
    await assert.rejects(request(), (error) => error instanceof AuthApiError
      && error.code === 'gemini_not_ready' && error.message === 'Gemini 尚未就緒，請重新驗證。');
  }
});

test('identity operations forward lifetime cancellation without automatic retries', async (t) => {
  const controller = new AbortController();
  let requests = 0;
  mockFetch(t, async (_input, init) => {
    requests += 1;
    assert.equal(init.signal, controller.signal);
    throw new DOMException('aborted', 'AbortError');
  });
  await assert.rejects(getCurrentIdentity(controller.signal), { name: 'AbortError' });
  await assert.rejects(login('employee-a', 'secret', controller.signal), { name: 'AbortError' });
  await assert.rejects(logout(controller.signal), { name: 'AbortError' });
  assert.equal(requests, 3);
});
