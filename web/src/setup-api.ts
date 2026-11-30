export interface GeminiSetup {
  state: 'checking' | 'ready' | 'blocked';
  code?: string;
  message?: string;
}

const unavailableMessage = '目前無法確認 Gemini 狀態，請稍後重新驗證。';

async function requestSetup(method: 'GET' | 'POST', signal?: AbortSignal): Promise<GeminiSetup> {
  const response = await fetch('/api/setup/gemini', {
    method,
    credentials: 'same-origin',
    cache: 'no-store',
    ...(signal ? { signal } : {}),
    ...(method === 'POST' ? { headers: { 'Content-Type': 'application/json' }, body: '{}' } : {}),
  });
  if (!response.ok) throw new Error(unavailableMessage);
  let body: unknown;
  try {
    body = await response.json();
  } catch {
    throw new Error(unavailableMessage);
  }
  if (body === null || typeof body !== 'object' || !('state' in body)
    || typeof body.state !== 'string'
    || !['checking', 'ready', 'blocked'].includes(body.state)
    || ('code' in body && body.code !== null && typeof body.code !== 'string')
    || ('message' in body && body.message !== null && typeof body.message !== 'string')) {
    throw new Error(unavailableMessage);
  }
  return {
    state: body.state as GeminiSetup['state'],
    ...('code' in body && typeof body.code === 'string' ? { code: body.code } : {}),
    ...('message' in body && typeof body.message === 'string' ? { message: body.message } : {}),
  };
}

export function getGeminiSetup(signal?: AbortSignal): Promise<GeminiSetup> {
  return requestSetup('GET', signal);
}

export function retryGeminiSetup(signal?: AbortSignal): Promise<GeminiSetup> {
  return requestSetup('POST', signal);
}
