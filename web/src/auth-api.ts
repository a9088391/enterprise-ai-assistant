export interface AuthIdentity {
  userId: string;
  userName: string;
  displayName: string;
  department: string;
  roles: string[];
}

export class AuthApiError extends Error {
  readonly code?: string;

  constructor(message: string, code?: string) {
    super(message);
    this.name = 'AuthApiError';
    this.code = code;
  }
}

async function authFailure(response: Response, fallback: string): Promise<AuthApiError> {
  if (response.status === 503) {
    try {
      const body: unknown = await response.json();
      if (body !== null && typeof body === 'object' && 'code' in body && body.code === 'gemini_not_ready') {
        return new AuthApiError('Gemini 尚未就緒，請重新驗證。', 'gemini_not_ready');
      }
    } catch {
      // 失敗內容不可成為使用者可見的伺服器診斷。
    }
  }
  return new AuthApiError(fallback);
}

async function readIdentity(response: Response): Promise<AuthIdentity> {
  const formatError = '登入服務回覆格式不正確，請重新確認登入狀態。';
  let body: unknown;
  try {
    body = await response.json();
  } catch {
    throw new AuthApiError(formatError);
  }
  if (body === null || typeof body !== 'object') throw new AuthApiError(formatError);
  const identity = body as Record<string, unknown>;
  if (
    !['userId', 'userName', 'displayName', 'department'].every(
      (key) => typeof identity[key] === 'string' && identity[key].trim().length > 0,
    )
    || !Array.isArray(identity.roles)
    || !identity.roles.every((role: unknown) => typeof role === 'string' && role.trim().length > 0)
  ) {
    throw new AuthApiError(formatError);
  }
  return body as AuthIdentity;
}

export async function getCurrentIdentity(signal?: AbortSignal): Promise<AuthIdentity | null> {
  const response = await fetch('/api/auth/me', { credentials: 'same-origin', cache: 'no-store', ...(signal ? { signal } : {}) });
  if (response.status === 401) return null;
  if (!response.ok) throw await authFailure(response, '目前無法確認登入狀態，請稍後再試。');
  return readIdentity(response);
}

export async function login(userName: string, password: string, signal?: AbortSignal): Promise<AuthIdentity> {
  const response = await fetch('/api/auth/login', {
    method: 'POST',
    ...(signal ? { signal } : {}),
    credentials: 'same-origin',
    cache: 'no-store',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ userName, password }),
  });
  if (response.status === 401) throw new AuthApiError('帳號或密碼不正確，請重新輸入。');
  if (!response.ok) throw await authFailure(response, '目前無法登入，請確認本機示範登入設定後再試。');
  return readIdentity(response);
}

export async function logout(signal?: AbortSignal): Promise<void> {
  const response = await fetch('/api/auth/logout', {
    method: 'POST',
    ...(signal ? { signal } : {}),
    credentials: 'same-origin',
    cache: 'no-store',
  });
  // 401 表示已無有效身分；呼叫端仍會以 me 重新確認。
  if (response.status !== 204 && response.status !== 401) {
    throw await authFailure(response, '目前無法確認登出結果，請重新確認登入狀態。');
  }
}
