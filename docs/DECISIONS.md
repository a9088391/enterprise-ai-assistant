# 決策紀錄

## D-001：Ticket 01 固定使用 Mock

- 狀態：採用
- 決策：Ticket 01 的驗收範圍固定使用 `MockLlmProvider`，不接受、不儲存或使用 API Key，也不發出模型 API 請求。Ticket 02 曾加入明確選取 OpenAI 的路徑；先前活動供應商與流程見歷史 D-010；現行流程見 D-011。
- 原因：本票驗收要求無 Key 仍可啟動和操作，外部模型請求與費用均為 0。
- 影響：此處畫面與 Mock 行為描述 Ticket 01 驗收時的歷史狀態；OpenAI 路徑亦為歷史合約。現行產品流程見 D-011。

## D-002：以 Docker Compose 啟動單機 Mock Demo

- 狀態：採用
- 決策：Compose 使用標準 bridge network。Web 服務用 Nginx 提供 Vue 靜態檔，並以服務名稱 `api:8080` 代理 `/api/`、`/health/` 及 `/openapi/`。API 使用 ASP.NET Core 10，容器內監聽 8080。Ticket 01／02 時期可選的 `OPENAI_API_KEY` 與 `OPENAI_MODEL` 只傳給 API 容器；Gemini 歷史設定見 D-010；現行產品流程見 D-011。
- 原因：可由單一來源提供頁面與同源 API，不必增加 CORS 設定。Ticket 01 不需要資料庫或雲端服務。
- 影響：預設只將 Web `127.0.0.1:8080` 和 API `127.0.0.1:5070` 發佈至宿主機。Compose 使用 Development 環境以啟用 OpenAPI。

## D-003：訊息長度限制為 2000 個 UTF-16 字元

- 狀態：採用
- 決策：空白訊息或長度超過 2000 個 UTF-16 字元時回傳 `400`。
- 原因：沿用本票核准的 API 驗收條件及 .NET 字串長度語意。
- 影響：前端顯示 API 驗證錯誤，不依字素叢集或 UTF-8 位元組長度計算。

## D-004：記錄本階段技術版本

- 狀態：採用
- 決策：後端使用 .NET 10 與 `Microsoft.AspNetCore.OpenApi` 10.0.14。前端使用 Vue 3.5.45、Vite 7.3.8、Node.js `>=22.12.0 <23` 及 npm `>=10.9.0`。容器使用官方 .NET 10、Node 22 Alpine 及 Nginx Alpine 映像。
- 原因：版本依交付時已核對的方案、lockfile、環境及 ticket handoff 記錄。
- 影響：本機前端安裝使用 `npm ci`，以 lockfile 還原相依套件。

## D-005：OpenAI 設定只由後端提供，預設保留 Mock（歷史設定）

- 狀態：歷史（現行流程見 D-011）
- 決策：一般聊天的 API 從 `OPENAI_API_KEY` 與 `OPENAI_MODEL` 讀取 OpenAI 設定，支援執行環境變數和 .NET User Secrets。Compose 僅將可選設定傳給 API。沒有預設模型；必須在聊天頁明確選取 OpenAI 並送出，才會發出上游請求。OpenAI 知識問答的 Embeddings 設定見 [D-009](#d-009-ticket-07-明確選用-openai-知識問答)。
- 原因：憑證不得交給瀏覽器，且本機 Mock 體驗在沒有 Key 時仍須可用。
- 影響：未設定 Key 或模型時，明確選取 OpenAI 會回傳安全的 `503`；此時仍可切回 Mock。真實 OpenAI 請求可能產生 API 費用，目前測試使用假 HTTP，未執行真實呼叫。

## D-006：Ticket 03 使用本機 PostgreSQL 持久化示範身份

- 狀態：採用
- 決策：Compose 使用 `postgres:17-alpine`，以 named volume 保存 Identity 資料庫，不發布 PostgreSQL 宿主機埠。API 等 PostgreSQL healthcheck 通過後啟動；只在 Development 且 `DemoAuth__Enabled=true` 時執行 Identity migration 與示範身份 seed。資料庫為 `enterprise_ai`，帳號為 `enterprise_ai`；操作者透過本機 `.env` 提供 `POSTGRES_PASSWORD`。五個示範身份為 `employee-a`、`employee-b`、`manager-a`、`manager-b`、`admin`，其密碼只透過五個 `DEMO_*_PASSWORD` 變數傳給 API。Compose 不將資料庫或登入密碼傳給 Web。
- 原因：本機示範可使用持久化登入身份，不需要正式資料庫憑證或 OpenAI Key。PostgreSQL 及示範密碼由本機隨機產生，且 `.env` 不提交。
- 影響：第一次 Compose 啟動前必須建立本機 `.env` 並保留相同密碼。一般停止／重啟沿用 named volume；seed 僅補齊缺少的角色和帳號，不會覆寫既有帳號、角色或密碼。沒有 OpenAI 設定時，聊天仍使用 Mock。此票只加入 Identity 資料庫與登入示範，聊天歷史及受保護業務資料仍待後續實作。

## D-007：Ticket 05 使用 pgvector 映像建立固定 Markdown 索引

- 狀態：採用
- 決策：只取代 D-006 的 PostgreSQL container image 選擇：使用 `pgvector/pgvector:0.8.7-pg17-bookworm`（PostgreSQL `17.12`、pgvector `0.8.7`）。保留 `enterprise_ai` 資料庫、named volume、內部連線與不發布宿主機 DB 埠。Migration 啟用 `vector` extension 並建立 `KnowledgeChunks`；Development 示範啟動會以本機固定詞彙提供者，在 SQL 中重建共同可讀 Markdown 索引。Ticket 06 增加的主管限定固定集合與檢索範圍見 [D-008](#d-008-ticket-06-在-sql-檢索前套用主管文件範圍)。
- 原因：Ticket 05 需要本機 PostgreSQL 向量檢索；維持 PostgreSQL 17 並沿用既有資料卷，不需清除身份或簽核資料。
- 影響：啟動時原子取代固定知識索引集合；一般重啟可重建索引，不會覆寫身份或簽核資料。Mock 知識問答不呼叫外部 Embedding 或模型服務，也不需要 OpenAI Key；D-006 的資料庫帳號、密碼、volume 與網路設定保持有效。

## D-008：Ticket 06 在 SQL 檢索前套用主管文件範圍

- 狀態：採用
- 決策：共同可讀的五個 chunk 與主管限定的一個 chunk 使用兩個分開的固定集合，均為 `vector(6)`。API 依目前資料庫角色在 SQL 中先限制可讀集合，再執行 pgvector 排序與 `LIMIT`；Employee 讀共同集合，Manager 與 Admin 可讀共同及主管限定集合。Development 示範啟動以單一交易一併重建兩個集合。
- 原因：同一個問題對不同身份必須依權限檢索；授權在資料庫查詢階段生效，避免受限 chunk 進入員工的檢索結果與來源。
- 影響：員工無可讀依據時仍回覆一般資料不足訊息且 `sources` 為空；匿名／登出後知識查詢維持 `401`，無有效角色維持 `403`，一般匿名 Mock 聊天不變。Ticket 05 downgrade 只檢索共同集合。此變更不需 schema migration 或新相依套件；無外部模型／Embedding API 呼叫或費用。

## D-009：Ticket 07 明確選用 OpenAI 知識問答（歷史設定）

- 狀態：歷史（現行流程見 D-011）
- 決策：聊天與知識問答預設使用 Mock；每次切換模式或登入身份都重設為 Mock。一般聊天只需 `OPENAI_API_KEY` 與 `OPENAI_MODEL`；知識問答另需 `OPENAI_EMBEDDING_MODEL`，僅接受 `text-embedding-3-small` 或 `text-embedding-3-large`，向量維度固定為 256。Compose 將此設定只傳給 API。
- 原因：只有使用者明確選取 OpenAI 並送出時才呼叫外部服務；資料權限先限制檢索範圍，避免無權片段進入 Embeddings 或 Responses 請求。
- 影響：Embeddings 收到問題與本次授權範圍內缺少向量的 chunk；Responses 以使用者問題為輸入，提示只附本次檢索到且授權可讀的 chunk。來源以資料庫檢索結果為準；沒有依據時略過 Responses。快取是按模型與 chunk 隔離的衍生資料，固定索引重建時連鎖清除；啟動與重建只做本機作業，之後明確使用 OpenAI 時才可能重新計算。未設定 Key 時回 `503 openai_not_configured`，可切回 Mock。接線以測試替身驗證，真實服務未實測；Mock 呼叫數與費用為 0。

## D-010：Gemini 明確選用模式（歷史設定）

- 狀態：歷史；目前產品流程見 D-011
- 決策：聊天與知識問答介面只提供 Mock 與 Gemini。兩模式預設 Mock，每次切換模式或登入身份都重設為 Mock；只有使用者明確選取 Gemini 並送出才會呼叫外部服務。`GEMINI_API_KEY` 是唯一必要的 Gemini 設定；預設文字生成模型為 `gemini-3.1-flash-lite`，預設 Embeddings 模型為 `gemini-embedding-2`（768 維）。`GEMINI_MODEL` 與 `GEMINI_EMBEDDING_MODEL` 為選配覆寫，Embeddings 只支援 `gemini-embedding-2`。Compose 只將 Gemini 設定傳給 API，不傳給 Web。
- 原因：保留不用 Key 也能操作的本機 Mock，同時讓使用者明確選擇時可以使用 Gemini；API Key 不得傳至瀏覽器。
- 影響：先由 SQL 依目前身份限制可讀範圍，再將問題與範圍內缺少向量的片段送至 Embeddings；完成向量化後執行 pgvector 排序。Gemini 文字生成接收問題，並只附上本次檢索到且授權可讀的片段；引用仍來自資料庫，無可用依據時略過文字生成。衍生向量快取依模型與 chunk 隔離，知識索引啟動／重建時連鎖清除；啟動與重建不呼叫 Gemini，後續只有明確選用時才可能再計算。缺少 Key 時回 `503 gemini_not_configured`，可切回 Mock；既有角色授權、`401`／`403` 標準回應、舊 schema、migration、named volume、身份與簽核資料保留。Migration `20261129190000_AddGeminiKnowledgeEmbeddings` 新增獨立的 `GeminiKnowledgeEmbeddings` `vector(768)` 快取表。本機示範啟動會自動套用，與 Gemini 設定無關；down migration 只刪此快取表，並僅在專用 fixture 驗證 rollback。
- 費用與驗證：此歷史流程中 Mock 不呼叫模型或 Embeddings，Gemini 接線使用 HTTP 測試替身，未實測真實 Gemini API。


## D-011：本機展示須先完成 Gemini 就緒驗證

- 狀態：現行決策；後端、Vue、瀏覽器與無 Key Compose 驗收已完成
- 決策：本機招聘展示在一般頁面與聊天 API 可用前，必須有有效 Gemini Key，且後端以固定合成請求確認文字生成及 Embeddings 均可用。驗證不得使用員工、使用者或知識文件內容。未設定或未通過時，應保留設定引導與即時健康狀態，但不提供一般聊天／知識問答，也不提供 Mock 選項。就緒後一般聊天與知識問答預設使用 Gemini。
- 設定介面：Gemini 設定在 API 啟動時讀取並固定為全應用共用設定；修改 `.env` 後，原生模式需重啟 API，Compose 模式需重建 API 並重啟 Web 代理，才會載入新設定並重新驗證。API 位址改變時，Nginx 可能仍使用快取的舊位址；從瀏覽器確認同源 `/health/live` 回 HTTP `200` 後再重試。此恢復流程保留 `.env`、PostgreSQL volume 與既有密碼。Key 只由後端讀取，瀏覽器不得接收或傳送 Key。`GET /api/setup/gemini` 僅讀取狀態；`ready`／`checking` 回應包含 `code: null`、`message: null`，`blocked` 回應安全的錯誤代碼與訊息。`POST /api/setup/gemini` 接受空 JSON `{}`，等待共用中的驗證工作；失敗後 30 秒才可重試，`ready` 狀態會快取而不重複驗證。驗證總逾時 20 秒。
- 保留事項：既有身份與角色授權、PostgreSQL／pgvector、資料卷、埠、六個本機密碼產生流程、簽核資料與知識來源授權維持。舊 OpenAI／Gemini 明確選用行為與其驗證數字均屬歷史，不代表已呼叫或驗證真實 Gemini 服務。
- 費用與驗證：合成啟動／重試驗證和實際 Gemini 使用可能消耗專案額度；依 Google [定價](https://aistudio.google.com/docs/pricing)及[速率限制](https://aistudio.google.com/docs/rate-limits)。後端測試 225/225 通過、0 項略過（含隔離 PostgreSQL、Gemini 假服務及無效設定處理），Vue 測試 27/27、型別檢查與建置通過。桌面及 390×844 行動瀏覽器以假 Gemini、真實 pgvector 驗證登入、兩次獨立回覆、行內可展開來源、同部門不同角色的檢索權限、切換身份後清除舊回答與來源、鍵盤操作、無水平溢位及無相關主控台錯誤。從全新一次性 Git clone 以空 Key `.env`、空 PostgreSQL volume 與內部無外網 API 網路建置並啟動實際 API／Web 映像；API 容器重建後，Docker DNS 直連新 API 回 `200`，但 Nginx 起初仍使用快取的舊位址而回 `502`；重啟 Web 後，同源 health 回 `200`，設定 GET／POST 為 no-store 且回安全 `blocked` 狀態；未指定 provider、`mock`、`gemini` 的聊天請求均回 `503`。未呼叫真實 Gemini API。
