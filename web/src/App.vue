<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue';
import { AuthApiError, getCurrentIdentity, login, logout } from './auth-api';
import type { AuthIdentity } from './auth-api';
import { ChatApiError, sendChatMessage } from './chat-api';
import type { ChatMode, ChatResponse } from './chat-api';
import { getGeminiSetup, retryGeminiSetup } from './setup-api';
import type { GeminiSetup } from './setup-api';

type TurnStatus = 'pending' | 'failed' | 'answered';
interface ChatTurn {
  id: number;
  question: string;
  mode: ChatMode;
  status: TurnStatus;
  response?: ChatResponse;
  error?: string;
}

const setup = ref<GeminiSetup>({ state: 'checking' });
const isSetupPending = ref(false);
const setupFeedback = ref('');
const setupButton = ref<HTMLButtonElement | null>(null);
const turns = ref<ChatTurn[]>([]);
const draft = ref('');
const selectedMode = ref<ChatMode>('general');
const suggestedQuestion = computed(() => selectedMode.value === 'knowledge'
  ? '國內出差住宿費最高可以報多少？' : '什麼是冪等性？');
const isPending = ref(false);
const identity = ref<AuthIdentity | null>(null);
const identityKnown = ref(false);
const isAuthPending = ref(false);
const authError = ref('');
const userName = ref('employee-a');
const password = ref('');
const passwordInput = ref<HTMLInputElement | null>(null);
const verifyButton = ref<HTMLButtonElement | null>(null);
const accountDetails = ref<HTMLDetailsElement | null>(null);
const isBusy = computed(() => isPending.value || isAuthPending.value);
const accountLabel = computed(() => isAuthPending.value ? '確認登入中' : identity.value?.displayName
  ?? (identityKnown.value ? '未登入' : '確認登入狀態'));
const conversationElement = ref<HTMLElement | null>(null);
const messageInput = ref<HTMLTextAreaElement | null>(null);
let nextTurnId = 0;
let mounted = true;
let pollTimer: ReturnType<typeof setTimeout> | undefined;
let setupController: AbortController | undefined;
let requestController: AbortController | undefined;
let pollCount = 0;
const maxPollCount = 20;

function canSendMode(mode: ChatMode): boolean {
  return setup.value.state === 'ready' && identityKnown.value && !isBusy.value
    && (mode !== 'knowledge' || identity.value !== null);
}
const canChat = computed(() => canSendMode(selectedMode.value));

function clearConversation(): void {
  turns.value = [];
  draft.value = '';
  selectedMode.value = 'general';
}

function clearPolling(): void {
  clearTimeout(pollTimer);
  pollTimer = undefined;
}

async function returnToSetup(): Promise<void> {
  clearPolling();
  clearConversation();
  identity.value = null;
  identityKnown.value = false;
  password.value = '';
  authError.value = '';
  setup.value = { state: 'blocked' };
  setupFeedback.value = 'Gemini 尚未就緒，請重新驗證。';
  await nextTick();
  if (mounted) setupButton.value?.focus();
}

async function checkSetup(retry = false): Promise<void> {
  if (isSetupPending.value || setup.value.state === 'ready') return;
  clearPolling();
  if (retry) pollCount = 0;
  isSetupPending.value = true;
  setupFeedback.value = '';
  const controller = new AbortController();
  setupController = controller;
  // POST 等候後端最長 20 秒的驗證，額外保留傳輸與回應時間。
  const timeout = setTimeout(() => controller.abort(), retry ? 25000 : 10000);
  let ready = false;
  try {
    const result = await (retry ? retryGeminiSetup(controller.signal) : getGeminiSetup(controller.signal));
    if (!mounted) return;
    setup.value = result;
    ready = result.state === 'ready';
    if (result.state === 'checking') {
      pollCount += 1;
      if (pollCount < maxPollCount) pollTimer = setTimeout(() => { void checkSetup(); }, 1500);
      else {
        setup.value = { state: 'blocked' };
        setupFeedback.value = '驗證尚未完成，請稍後重新驗證。';
      }
    }
  } catch {
    if (!mounted) return;
    setup.value = { state: 'blocked' };
    setupFeedback.value = '目前無法確認 Gemini 狀態，請稍後重新驗證。';
  } finally {
    clearTimeout(timeout);
    if (setupController === controller) setupController = undefined;
    if (mounted) isSetupPending.value = false;
  }
  // 只有驗證就緒後才讀取身分；設定輪詢不會觸發登入或聊天。
  if (ready && mounted) await updateIdentity('check');
}

async function updateIdentity(action: 'check' | 'login' | 'logout'): Promise<void> {
  if (setup.value.state !== 'ready' || isBusy.value) return;
  // 聊天與身分操作互斥，避免舊請求在切換身分後寫回對話。
  isAuthPending.value = true;
  authError.value = '';
  const previousIdentity = identity.value;
  const wasKnown = identityKnown.value;
  identityKnown.value = false;
  identity.value = null;
  if (action !== 'check') clearConversation();
  const submittedPassword = password.value;
  password.value = '';
  const controller = new AbortController();
  requestController = controller;
  try {
    let expectedUserId: string | null | undefined;
    if (action === 'login') expectedUserId = (await login(userName.value, submittedPassword, controller.signal)).userId;
    if (action === 'logout') {
      await logout(controller.signal);
      expectedUserId = null;
    }
    const currentIdentity = await getCurrentIdentity(controller.signal);
    if (!mounted) return;
    if (expectedUserId !== undefined && (currentIdentity?.userId ?? null) !== expectedUserId) {
      throw new AuthApiError('身分變更後的確認結果不一致，請重新確認登入狀態。');
    }
    if (!wasKnown || previousIdentity?.userId !== currentIdentity?.userId) clearConversation();
    identity.value = currentIdentity;
    identityKnown.value = true;
    if (accountDetails.value) accountDetails.value.open = false;
  } catch (error) {
    if (!mounted) return;
    if (error instanceof AuthApiError && error.code === 'gemini_not_ready') {
      await returnToSetup();
      return;
    }
    clearConversation();
    authError.value = error instanceof AuthApiError
      ? error.message : '目前無法連線至登入服務，請重新確認登入狀態。';
    if (accountDetails.value) accountDetails.value.open = true;
  } finally {
    if (requestController === controller) requestController = undefined;
    if (mounted) {
      isAuthPending.value = false;
      await nextTick();
      if (setup.value.state === 'ready') {
        if (identityKnown.value) messageInput.value?.focus();
        else if (action === 'login') passwordInput.value?.focus();
        else verifyButton.value?.focus();
      }
    }
  }
}

onMounted(() => { void checkSetup(); });
onBeforeUnmount(() => {
  mounted = false;
  clearPolling();
  setupController?.abort();
  requestController?.abort();
});

async function scrollToLatest(): Promise<void> {
  await nextTick();
  const conversation = conversationElement.value;
  if (mounted && conversation) conversation.scrollTop = conversation.scrollHeight;
}

function fillSuggestion(): void {
  if (!canChat.value) return;
  draft.value = suggestedQuestion.value;
  messageInput.value?.focus();
}

async function sendTurn(turn: ChatTurn): Promise<void> {
  if (!canSendMode(turn.mode)) return;
  isPending.value = true;
  turn.status = 'pending';
  turn.error = undefined;
  const controller = new AbortController();
  requestController = controller;
  let verifyIdentity = false;
  await scrollToLatest();
  try {
    const response = await sendChatMessage(turn.question, 'gemini',
      turn.mode === 'knowledge' ? 'knowledge' : undefined, controller.signal);
    if (!mounted) return;
    turn.response = response;
    turn.status = 'answered';
    if (draft.value === turn.question) draft.value = '';
  } catch (error) {
    if (!mounted) return;
    if (error instanceof ChatApiError && error.status === 503 && error.code === 'gemini_not_ready') {
      await returnToSetup();
      return;
    }
    if (error instanceof ChatApiError && error.status === 401) {
      clearConversation();
      identity.value = null;
      identityKnown.value = false;
      authError.value = error.message;
      if (accountDetails.value) accountDetails.value.open = true;
      verifyIdentity = true;
      return;
    }
    turn.status = 'failed';
    turn.error = error instanceof ChatApiError
      ? error.message : '目前無法連線至聊天服務，請確認本機 API 已啟動後再試。';
  } finally {
    if (requestController === controller) requestController = undefined;
    if (mounted) {
      isPending.value = false;
      await scrollToLatest();
      if (verifyIdentity) verifyButton.value?.focus();
    }
  }
}

async function submitMessage(): Promise<void> {
  const mode = selectedMode.value;
  if (!canSendMode(mode)) return;
  const question = draft.value;
  const previousTurn = turns.value.at(-1);
  const turn = previousTurn?.status === 'failed' && previousTurn.question === question && previousTurn.mode === mode
    ? previousTurn : { id: ++nextTurnId, question, mode, status: 'pending' as const };
  if (turn !== previousTurn) turns.value.push(turn);
  await sendTurn(turn);
}

</script>

<template>
  <div class="app-shell">
    <header class="top-bar">
      <h1>企業 AI 助理</h1>
      <div v-if="setup.state === 'ready'" class="header-controls">
        <span class="connection-status"><span aria-hidden="true"></span>Gemini 已連線</span>
        <details ref="accountDetails" class="account-menu">
          <summary>
            <svg class="account-icon" viewBox="0 0 32 32" fill="none" aria-hidden="true"><circle cx="16" cy="16" r="16" fill="currentColor"/><circle cx="16" cy="11" r="5" fill="white"/><path d="M7 27c0-9 18-9 18 0" stroke="white" stroke-width="3" stroke-linecap="round"/></svg>
            <span>{{ accountLabel }}</span><span class="disclosure-arrow" aria-hidden="true">⌄</span>
          </summary>
          <section class="auth-panel" aria-labelledby="auth-title" :aria-busy="isAuthPending">
            <h2 id="auth-title">帳戶</h2>
            <p v-if="isAuthPending" class="auth-status" role="status">正在確認登入狀態…</p>
            <p v-else-if="identityKnown && identity" class="auth-status" role="status">
              {{ identity.displayName }}（{{ identity.userName }}）
              <span>{{ identity.roles.join('、') }} · {{ identity.department }}</span>
            </p>
            <p v-else class="auth-status" role="status">{{ identityKnown ? '登入後可使用知識問答。' : '請重新確認登入狀態或登入。' }}</p>
            <form class="auth-form" @submit.prevent="updateIdentity('login')">
              <div class="auth-field"><label for="demo-account">帳號</label>
                <select id="demo-account" v-model="userName" :disabled="isBusy" autocomplete="username">
                  <option value="employee-a">employee-a</option><option value="employee-b">employee-b</option>
                  <option value="manager-a">manager-a</option><option value="manager-b">manager-b</option><option value="admin">admin</option>
                </select>
              </div>
              <div class="auth-field"><label for="demo-password">密碼</label>
                <input id="demo-password" ref="passwordInput" v-model="password" type="password" autocomplete="current-password" required maxlength="1024" :disabled="isBusy">
              </div>
              <div class="auth-actions">
                <button class="primary-button" type="submit" :disabled="isBusy">{{ identity ? '登入並切換身分' : '登入' }}</button>
                <button v-if="identity || !identityKnown" class="secondary-button" type="button" :disabled="isBusy" @click="updateIdentity('logout')">登出</button>
              </div>
            </form>
            <p class="auth-help">使用本機設定的登入密碼。切換身分或登出會清除對話。</p>
            <p v-if="authError" class="auth-error" role="alert">{{ authError }}</p>
            <button v-if="!identityKnown && !isAuthPending" ref="verifyButton" class="secondary-button" type="button" :disabled="isBusy" @click="updateIdentity('check')">重新確認登入狀態</button>
          </section>
        </details>
      </div>
    </header>

    <main v-if="setup.state !== 'ready'" class="setup-screen" :aria-busy="isSetupPending || setup.state === 'checking'">
      <section class="setup-content" aria-labelledby="setup-title">
        <svg class="setup-icon" viewBox="0 0 80 80" fill="none" aria-hidden="true"><rect x="2" y="2" width="76" height="76" rx="10" stroke="currentColor" stroke-width="2.5"/><circle cx="47" cy="31" r="14" stroke="currentColor" stroke-width="3"/><path d="m37 41-17 17v7h8v-7h7v-7m16-27h.1" stroke="currentColor" stroke-width="3" stroke-linecap="round" stroke-linejoin="round"/></svg>
        <h2 id="setup-title">驗證 Gemini API Key</h2>
        <p class="setup-description">{{ setup.state === 'checking' ? '正在確認 Gemini 連線…' : setup.code === 'gemini_key_missing' ? '請在後端設定 GEMINI_API_KEY' : setup.message || 'Gemini 尚未就緒，請重新驗證。' }}</p>
        <p v-if="setup.code === 'gemini_key_missing' || setup.code === 'gemini_configuration_invalid'" class="setup-help">請依 README 設定；更新後重新建立 API 服務，再重新驗證。</p>
        <p v-if="setupFeedback" class="setup-feedback" role="alert">{{ setupFeedback }}</p>
        <button ref="setupButton" class="primary-button setup-button" type="button" :disabled="isSetupPending || setup.state === 'checking'" @click="checkSetup(true)">{{ isSetupPending || setup.state === 'checking' ? '驗證中…' : '重新驗證' }}</button>
      </section>
    </main>

    <main v-else class="workspace" :aria-busy="isBusy">
      <nav class="mode-navigation" aria-label="聊天模式">
        <button class="mode-button" :class="{ selected: selectedMode === 'general' }" :aria-pressed="selectedMode === 'general'" type="button" :disabled="isBusy || !identityKnown" @click="selectedMode = 'general'">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M5 4h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2h-8l-6 4v-4a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2Z" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"/></svg>一般聊天
        </button>
        <button class="mode-button" :class="{ selected: selectedMode === 'knowledge' }" :aria-pressed="selectedMode === 'knowledge'" type="button" :disabled="isBusy || !identityKnown || !identity" @click="selectedMode = 'knowledge'">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M12 5C9 3 5 3 2 4v16c4-1 7-1 10 1m0-16c3-2 7-2 10-1v16c-4-1-7-1-10 1m0-16v16" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"/></svg>知識問答
        </button>
        <p v-if="!identity" class="navigation-help">登入後使用知識問答</p>
      </nav>

      <section class="chat-canvas" aria-label="聊天工作區">
        <section v-if="turns.length === 0" class="welcome" aria-labelledby="welcome-title">
          <span class="welcome-mark" aria-hidden="true">✦</span>
          <h2 id="welcome-title">今天想了解什麼？</h2>
          <p>{{ selectedMode === 'knowledge' ? '查詢企業知識，找到有依據的回答。' : '從一個問題開始。' }}</p>
          <button class="suggestion-button" type="button" :disabled="!canChat" @click="fillSuggestion">{{ suggestedQuestion }}<span aria-hidden="true">↗</span></button>
        </section>
        <section v-else ref="conversationElement" class="conversation" aria-label="對話內容" tabindex="0">
          <article v-for="turn in turns" :key="turn.id" class="turn" :class="{ 'has-sources': turn.response?.sources?.length }">
            <div class="message user-message"><span class="sr-only">你：</span><p>{{ turn.question }}</p></div>
            <div class="message assistant-message">
              <span class="sr-only">企業 AI 助理：</span>
              <p v-if="turn.response" class="answer-text">{{ turn.response.answer }}</p>
              <p v-else-if="turn.status === 'pending'" class="feedback" role="status">{{ turn.mode === 'knowledge' ? '正在查詢企業知識…' : '正在等待 Gemini 回覆…' }}</p>
              <div v-else-if="turn.status === 'failed'" class="error-feedback" role="alert">
                <p>{{ turn.error }}</p>
                <p class="retry-cost-notice">重新送出會再次呼叫 Gemini，可能使用額度或產生費用。</p>
                <button class="secondary-button" type="button" :disabled="!canSendMode(turn.mode)" :aria-label="`重新送出：${turn.question}`" @click="sendTurn(turn)">重新送出</button>
              </div>
              <div v-if="turn.response" class="answer-footer">
                <span class="response-meta">Gemini<span v-if="turn.response.model"> · {{ turn.response.model }}</span></span>
              </div>
            </div>
            <section v-if="turn.response?.sources?.length" class="inline-sources" :aria-label="`「${turn.question}」的參考來源`">
              <h3>參考來源</h3>
              <details v-for="source in turn.response.sources" :key="`${source.documentId}:${source.chunkId}`" class="source-card">
                <summary>
                  <svg class="document-icon" viewBox="0 0 28 34" fill="none" aria-hidden="true"><path d="M4 2h13l8 8v21H4V2Z" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/><path d="M17 2v9h8M9 17h11M9 23h11" stroke="currentColor" stroke-width="2"/></svg>
                  <span class="source-card-heading"><cite>{{ source.title }}</cite><span>{{ source.section }} · 版本 {{ source.version }}</span></span>
                  <svg class="source-chevron" viewBox="0 0 20 20" fill="none" aria-hidden="true"><path d="m4 7 6 6 6-6" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>
                </summary>
                <div class="source-evidence"><blockquote>{{ source.excerpt }}</blockquote><p>文件 {{ source.documentId }}</p><p>Chunk {{ source.chunkId }}</p></div>
              </details>
            </section>
          </article>
        </section>
        <div class="composer-container">
          <form class="composer" @submit.prevent="submitMessage">
            <label for="message" class="sr-only">訊息</label>
            <textarea id="message" ref="messageInput" v-model="draft" :disabled="!canChat" placeholder="輸入問題" rows="1"></textarea>
            <button class="primary-button send-button" type="submit" :disabled="!canChat">{{ isPending ? '處理中…' : '送出' }}</button>
          </form>
          <p class="composer-help">{{ selectedMode === 'knowledge' ? '問題與授權知識片段將傳送至 Gemini。' : '訊息將傳送至 Gemini。' }}可能使用額度或產生費用。</p>
        </div>
      </section>

    </main>
  </div>
</template>
