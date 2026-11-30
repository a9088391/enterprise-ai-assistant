import assert from 'node:assert/strict';
import { test } from 'node:test';
import { ChatApiError, sendChatMessage } from '../src/chat-api.ts';

test('posts the message with the default Gemini provider and returns the server response', async (t) => {
  const message = '什麼是冪等性？';
  const responseBody = {
    answer: 'Mock 回答',
    provider: 'mock',
    model: 'mock-v1',
    requestId: 'request-123',
    isMock: true,
    mode: 'general',
    conversationId: null,
    sources: [],
    toolExecutions: [],
    usage: null,
  };
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (input, init) => {
    assert.equal(input, '/api/chat');
    assert.equal(init.method, 'POST');
    assert.equal(init.headers['Content-Type'], 'application/json');
    assert.deepEqual(JSON.parse(init.body), { message, provider: 'gemini' });
    return new Response(JSON.stringify(responseBody), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  };
  t.after(() => { globalThis.fetch = originalFetch; });

  assert.deepEqual(await sendChatMessage(message), responseBody);
});

test('posts knowledge questions with the Mock provider and returns typed sources', async (t) => {
  const message = '國內出差住宿費最高可以報多少？';
  const responseBody = {
    answer: '每晚 2,500 元',
    provider: 'mock',
    model: 'mock-knowledge-v1',
    isMock: true,
    requestId: 'request-knowledge-123',
    mode: 'knowledge',
    sources: [{
      documentId: 'travel-policy',
      title: '出差管理辦法',
      version: '2026-01',
      section: '第 4 條 住宿費',
      chunkId: 'travel-policy-4-1',
      excerpt: '國內出差住宿費，每人每晚最高新臺幣 2,500 元。',
    }],
  };
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (input, init) => {
    assert.equal(input, '/api/chat');
    assert.equal(init.method, 'POST');
    assert.deepEqual(JSON.parse(init.body), { message, provider: 'mock', mode: 'knowledge' });
    return Response.json(responseBody);
  };
  t.after(() => { globalThis.fetch = originalFetch; });

  assert.deepEqual(await sendChatMessage(message, 'mock', 'knowledge'), responseBody);
});

test('posts an explicitly selected Gemini provider without credentials', async (t) => {
  const message = '整理這段文字';
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (input, init) => {
    assert.equal(input, '/api/chat');
    assert.deepEqual(init, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message, provider: 'gemini' }),
    });
    return new Response(JSON.stringify({
      answer: 'Gemini 回答',
      provider: 'gemini',
      model: 'server-selected-model',
    }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  };
  t.after(() => { globalThis.fetch = originalFetch; });

  assert.deepEqual(await sendChatMessage(message, 'gemini'), {
    answer: 'Gemini 回答',
    provider: 'gemini',
    model: 'server-selected-model',
  });
});

test('posts an explicitly selected Gemini knowledge request without credentials and preserves metadata and sources', async (t) => {
  const message = '國內出差住宿費最高可以報多少？';
  const responseBody = {
    answer: '每晚 2,500 元',
    provider: 'gemini',
    model: 'server-selected-model',
    isMock: false,
    requestId: 'request-gemini-knowledge-123',
    mode: 'knowledge',
    sources: [{
      documentId: 'travel-policy',
      title: '出差管理辦法',
      version: '2026-01',
      section: '第 4 條 住宿費',
      chunkId: 'travel-policy-4-1',
      excerpt: '國內出差住宿費，每人每晚最高新臺幣 2,500 元。',
    }],
  };
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (input, init) => {
    assert.equal(input, '/api/chat');
    assert.deepEqual(init, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message, provider: 'gemini', mode: 'knowledge' }),
    });
    return Response.json(responseBody);
  };
  t.after(() => { globalThis.fetch = originalFetch; });

  assert.deepEqual(await sendChatMessage(message, 'gemini', 'knowledge'), responseBody);
});

test('surfaces the server validation message for an HTTP error', async (t) => {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async () => new Response(JSON.stringify({
    code: 'invalid_message',
    message: '訊息不可空白，且長度不得超過 2000 個 UTF-16 字元。',
    traceId: 'trace-123',
  }), {
    status: 400,
    headers: { 'Content-Type': 'application/json' },
  });
  t.after(() => { globalThis.fetch = originalFetch; });

  await assert.rejects(
    sendChatMessage('  '),
    (error) => error instanceof ChatApiError
      && error.message === '訊息不可空白，且長度不得超過 2000 個 UTF-16 字元。',
  );
});

test('surfaces the safe server message when Gemini is not configured', async (t) => {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async () => new Response(JSON.stringify({
    code: 'gemini_not_configured',
    message: 'Gemini 服務尚未設定，請稍後再試。',
    traceId: 'trace-456',
  }), {
    status: 503,
    headers: { 'Content-Type': 'application/json' },
  });
  t.after(() => { globalThis.fetch = originalFetch; });

  await assert.rejects(
    sendChatMessage('整理這段文字', 'gemini'),
    (error) => error instanceof ChatApiError
      && error.message === 'Gemini 服務尚未設定，請稍後再試。',
  );
});


test('readiness failures preserve their code and hide diagnostic text', async (t) => {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async () => Response.json({ code: 'gemini_not_ready', message: 'private diagnostic' }, { status: 503 });
  t.after(() => { globalThis.fetch = originalFetch; });
  await assert.rejects(sendChatMessage('問題'), (error) => error instanceof ChatApiError
    && error.code === 'gemini_not_ready' && error.status === 503
    && error.message === 'Gemini 尚未就緒，請重新驗證。');
});

test('expired chat sessions use safe feedback and retain the HTTP status', async (t) => {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async () => Response.json({ code: 'authentication_required', message: 'private diagnostic' }, { status: 401 });
  t.after(() => { globalThis.fetch = originalFetch; });
  await assert.rejects(sendChatMessage('問題'), (error) => error instanceof ChatApiError
    && error.status === 401 && error.message === '登入已失效，請重新確認登入狀態。');
});

test('chat cancellation is owned by the caller and never retried', async (t) => {
  const controller = new AbortController();
  let requests = 0;
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (_input, init) => {
    requests += 1;
    assert.equal(init.signal, controller.signal);
    throw new DOMException('aborted', 'AbortError');
  };
  t.after(() => { globalThis.fetch = originalFetch; });
  await assert.rejects(sendChatMessage('問題', 'gemini', undefined, controller.signal), { name: 'AbortError' });
  assert.equal(requests, 1);
});

test('non-JSON chat failures retain safe fallback feedback', async (t) => {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async () => new Response('private diagnostic', { status: 502 });
  t.after(() => { globalThis.fetch = originalFetch; });
  await assert.rejects(sendChatMessage('問題'), (error) => error instanceof ChatApiError
    && error.status === 502 && error.code === undefined
    && error.message === '聊天服務目前無法處理此訊息，請稍後重試。');
});
