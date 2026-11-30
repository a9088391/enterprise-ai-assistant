export interface ChatResponse {
  answer: string;
  provider?: string;
  model?: string;
  requestId?: string;
  isMock?: boolean;
  mode?: ChatMode;
  conversationId?: string | null;
  sources?: ChatSource[];
  toolExecutions?: string[];
  usage?: unknown;
}

export type ChatProvider = 'mock' | 'gemini';
export type ChatMode = 'general' | 'knowledge';

export interface ChatSource {
  documentId: string;
  title: string;
  version: string;
  section: string;
  chunkId: string;
  excerpt: string;
}

export class ChatApiError extends Error {
  readonly code?: string;
  readonly status?: number;

  constructor(message: string, code?: string, status?: number) {
    super(message);
    this.name = 'ChatApiError';
    this.code = code;
    this.status = status;
  }
}

export async function sendChatMessage(
  message: string,
  provider: ChatProvider = 'gemini',
  mode?: ChatMode,
  signal?: AbortSignal,
): Promise<ChatResponse> {
  const response = await fetch('/api/chat', {
    method: 'POST',
    ...(signal ? { signal } : {}),
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(mode === 'knowledge'
      ? { message, provider, mode }
      : { message, provider }),
  });

  if (!response.ok) {
    let code: string | undefined;
    let errorMessage = '聊天服務目前無法處理此訊息，請稍後重試。';
    try {
      const body: unknown = await response.json();
      if (body !== null && typeof body === 'object' && 'code' in body && typeof body.code === 'string') {
        code = body.code;
      }
      if (
        body !== null
        && typeof body === 'object'
        && 'message' in body
        && typeof body.message === 'string'
        && body.message.trim()
      ) {
        errorMessage = body.message;
      }
    } catch {
      // 非 JSON 錯誤回應沿用通用訊息。
    }
    if (response.status === 503 && code === 'gemini_not_ready') errorMessage = 'Gemini 尚未就緒，請重新驗證。';
    if (response.status === 401) errorMessage = '登入已失效，請重新確認登入狀態。';
    throw new ChatApiError(errorMessage, code, response.status);
  }

  const body: unknown = await response.json();
  if (body === null || typeof body !== 'object' || !('answer' in body) || typeof body.answer !== 'string') {
    throw new ChatApiError('聊天服務回覆格式不正確，請稍後重試。');
  }
  return body as ChatResponse;
}
