# 實作計畫

## 交付界線

- Ticket 01：無 API Key 啟動並操作 Mock 聊天。包含本機 Docker Compose 啟動方式與必要交付文件。
- 歷史 Ticket 02：明確切換 OpenAI Responses 並安全處理供應商錯誤。API、Vue 接線、假 HTTP 測試及無 Key Compose／聊天重驗已完成；四個獨立 L3 Review lane 均完成，兩項修正已複驗，Ticket 02 已驗收接受。其 OpenAI 合約保留為歷史紀錄；歷史供應商設定見 D-010；現行流程決策見 D-011。
- Ticket 03：本機 PostgreSQL 持久化與五個示範身份登入。Main 已完成建置、測試、隔離 Compose 資料庫與瀏覽器驗證；本票範圍不包含聊天紀錄、受保護業務資料或 RAG。
- Ticket 04：提前交付單筆唯讀簽核查詢 API。Main 已驗證擁有人可讀、跨部門員工拒絕、匿名 `401`、查詢前後資料不變及無 Key Mock 聊天；本票不包含 AI Tool Calling 或完整簽核 Workflow。
- Ticket 05：固定預載 Markdown 知識問答。Main 已驗證 PostgreSQL／pgvector 全新啟動與既有資料卷 image 升級、重建索引、引用與無依據回答；本票不包含文件上傳、文件級 ACL 管理或 OpenAI 知識問答。
- 歷史 Ticket 07：OpenAI 知識問答採明確選用；一般聊天仍只需 Responses 設定，知識問答另需受限的 Embeddings 模型設定。接線以測試替身驗證，真實服務未實測；此歷史驗收不代表 Gemini 已驗證。
- 目前產品流程見 D-011：後端 readiness 與 Vue 設定頁已實作。後端測試 225/225、0 項略過（涵蓋無效 Key／模型字元格式、ready 知識問答與安全錯誤／恢復）；Vue 測試 27/27、型別檢查與建置通過。桌面及 390×844 行動瀏覽器以假 Gemini、真實 pgvector 驗證登入、兩次獨立回覆、行內可展開來源、同部門不同角色的檢索權限、切換身份後清除舊回答與來源、鍵盤展開、無水平溢位及無相關主控台錯誤。全新一次性 Git clone 的 Compose 驗收使用空 Key `.env`、空 PostgreSQL volume 與內部無外網 API 網路，實際 API／Web 映像建置並啟動。另驗證 `.env` 更新後重建 API：Docker DNS 直連新 API 回 `200`，但 Nginx 起初仍使用快取的舊位址而回 `502`；重啟 Web 後，同源 `/health/live` 回 `200`，再重試即可。設定 GET／POST 回 no-store 安全 `blocked`；未指定 provider、`mock`、`gemini` 的聊天請求均回 `503`。未呼叫真實 Gemini API。Gemini 設定於 API 啟動時讀取並固定；原生模式需重啟 API，Compose 模式需重建 API 並重啟 Web；若代理快取舊 API 位址，待同源 `/health/live` 回 `200` 後再重試。頁面 retry 不重載 `.env`；保留 `.env`、PostgreSQL volume、既有密碼、舊 schema、migration、身份與簽核資料。
- Ticket 01 未實作資料庫、登入、RAG、Tool Calling 或雲端部署。Ticket 03 完成本機 Identity 資料庫；Ticket 04 只授權讀取一筆示範簽核單；Ticket 05 只提供兩份共同可讀預載 Markdown。Phase 2 其餘業務資料與使用者資料隔離、Phase 3 文件管理與文件級 ACL、Phase 4 的 AI 工具和 Workflow 仍待實作。
- Ticket 01 的本機 build、test、Compose 與聊天操作已驗證。Ticket 02 的後端建置（0 警告、0 錯誤）、72 項測試、Vue 4 項測試、假 HTTP 瀏覽器檢查，以及最終無 Key Compose 啟動與 Mock 聊天重驗均已通過。四個獨立 L3 Review lane 均完成並複驗兩項修正，沒有待處理阻擋事項。

## 依賴順序

```text
Phase 0 Repository 與環境
  → Phase 1 Mock 聊天 MVP（Ticket 01）
    → 歷史：OpenAI Responses 與供應商錯誤（Ticket 02）
      → Phase 2 企業資料、登入與權限
        → Phase 3 文件知識庫與 RAG
          → Phase 4 Tool Calling 與受控 Workflow
            → Phase 5 作品集化、品質與文件
```

## Phase 0：Repository 與環境

- [x] 確認既有方案、API、測試專案與 Vue 專案，保留目前成果。
- [x] 提供 `.gitignore`、`.dockerignore`、`.env.example`、README、Docker Compose、實作計畫與決策紀錄。
- [x] 執行 `dotnet build EnterpriseAI.slnx`、`dotnet test EnterpriseAI.slnx`、`npm run build` 與 `npm test`，記錄實際結果。
- 預期檔案：`EnterpriseAI.slnx`、`src/`、`tests/`、`web/`、`.gitignore`、`.dockerignore`、`.env.example`、`README.md`、`compose.yaml`、`Dockerfile.api`、`Dockerfile.web`、`docker/nginx.conf`、`docs/`。
- 驗收：既有程式未被覆蓋，建置與測試實際執行，設定範例不含憑證。
- 驗證環境：.NET SDK `10.0.403`／Runtime `10.0.14`、Node.js `22.14.0`／npm `10.9.2`、Compose `5.5.0`／Engine `29.8.2`。建置映像內 npm 為 `10.9.9`。
- 驗證結果：`dotnet build EnterpriseAI.slnx` 0 警告、0 錯誤；`dotnet test EnterpriseAI.slnx` 16 項通過；前端型別檢查與建置通過，`npm test` 2 項通過。

## Phase 1：聊天 MVP

### Ticket 01：無 Key 的 Mock 聊天

- [x] `GET /health/live` 可用，`POST /api/chat` 呼叫 Mock provider 並回傳回答、Provider、Model 與 RequestId。
- [x] 空白和超過 2000 個 UTF-16 字元的訊息回傳 `400`。
- [x] Vue 聊天頁可送出問題，顯示載入、錯誤與 Mock 狀態。
- [x] Docker Compose 可啟動 API 和 Web，Nginx 以同源路徑代理 API。README 提供原生啟動指令。
- [x] 無 API Key 可完成聊天，外部模型 API 請求數為 0，費用為 0。
- 預期檔案：`src/EnterpriseAI.Api/`、`src/EnterpriseAI.Application/`、`src/EnterpriseAI.Infrastructure/`、`tests/EnterpriseAI.Api.Tests/`、`web/`、根目錄啟動檔與 README。
- 驗收結果：Compose 無 Key 與 `.env` 建置、啟動成功；Nginx Web 頁面可操作，API `5070` 健康檢查為 `200`；有效訊息回傳 `mock-v1`，空白及 2001 字元訊息回傳 `400`。Compose down 後重啟可再操作。桌面 `1280×720` 與行動 `390×844` 頁面互動已檢查，相同 API 映像在 `--network none` 下仍回傳 Mock。

### Ticket 02：OpenAI Responses 接線（歷史供應商）

- [x] 只有明確切換供應商且後端已設定 Key 與模型時才送出 OpenAI 請求，預設維持 Mock；缺少或不安全設定回傳安全的 `503`。
- [x] 以假 HTTP handler 驗證 Responses 請求、解析、取消、逾時、429、暫時性 5xx、空輸出與安全錯誤；確認上游 `incomplete` 回應映射為安全 `502`，並驗證 Key 符合 Bearer token 格式後才送出；後端建置 0 警告、0 錯誤，72 項測試通過。
- [x] Vue 4 項測試及假 HTTP 瀏覽器檢查通過；確認明確供應商切換、回傳實際模型、錯誤顯示及手動重送提示。
- [x] 重跑 Ticket 01 無 Key 啟動驗收，確認仍是零模型 API 請求。未設定 `OPENAI_API_KEY`、`OPENAI_MODEL` 時，API 回傳 Mock `200`（省略 provider）及明確指定 `mock` 的 `200`；無效訊息回傳 `400`，明確指定 `openai` 回傳安全的設定錯誤 `503`。桌面 `1280×720` 可成功聊天、顯示正確錯誤並切回 Mock；行動 `390×844` 重新載入後預設 Mock；相同 API 映像在 `--network none` 下回傳 `200 mock-v1`。Compose 設定解析確認可選 OpenAI 變數只注入 API。
- [x] 四個獨立 L3 Review lane 完成最終 VERIFY，並複驗兩項修正；Ticket 02 驗收接受，沒有待處理阻擋事項。本驗收沒有執行真實 OpenAI 呼叫，模型 API 請求與費用均為 0。
- 預期檔案：API、Application、Infrastructure、測試、Web 設定介面、Compose 設定與交付文件。
- 驗收：預設 Mock 與無 Key 行為維持可用；假 HTTP 測試不需真實 Key。真實 API 呼叫需另行授權，且獨立記錄其結果與費用。

## Phase 2：企業資料基礎、登入與權限

第一個面試展示里程碑先使用已核准的固定預載 Markdown、暫存聊天與核心情境；完整文件上傳、PDF、聊天歷史與 20 題 RAG 評估資料留待後續。

### Ticket 03：本機示範登入與 PostgreSQL 啟動

- [x] Compose 使用 PostgreSQL `17.12`，資料存於 named volume；資料庫不發布宿主機埠，API 等 healthcheck 通過後再啟動。
- [x] Development 且 `DemoAuth__Enabled=true` 時，API 啟動套用 Identity migration，並補齊 Employee、Manager、Admin 五個示範身份；既有帳號、角色與密碼不會被 seed 覆寫。
- [x] Compose 僅將五個 `.env` 示範登入密碼傳給 API；首次建立 `.env` 使用六組本機隨機密碼，OpenAI Key 與模型保持選配。
- [x] Main 驗證後端 81 項與前端 12 項測試、隔離 named volume migration、五個帳號登入、未登入 `401`、無 OpenAI 時 Mock 聊天、容器重建後身份 ID 保留，以及桌面 `1280`／行動 `390` 寬度瀏覽器檢查。沒有真實模型請求或費用。
- 驗證環境：.NET SDK `10.0.403`／Runtime `10.0.14`、PostgreSQL `17.12`、Node.js `22.14.0`／npm `10.9.2`、Docker Compose `5.5.0`。

### Ticket 04：唯讀簽核查詢與跨部門拒絕

- [x] `GET /api/approvals/{requestNo}` 從 PostgreSQL 只讀查詢；seed 建立 `PR20260038`，擁有人為 `employee-a`（Engineering），狀態為 `Pending`、目前第 2 關「部門主管」。
- [x] 只有目前 Identity `Employee` 角色、簽核單擁有人 ID 與部門均符合時回傳 `200` 和 `requestNo`、`status`、`currentStep`、`currentStepName`；`employee-b`（Finance）查同單為 `403 approval_access_denied`，沒有單據欄位。未登入為 `401`；未知或未授權的單號使用相同拒絕回應。`Manager`、`Admin` 沒有預設跨部門權限。
- [x] Main 在 Debug／Release 各執行完整後端測試 85 項通過、0 失敗、0 略過；兩種組態建置均為 0 警告、0 錯誤。Vue 建置及 12 項測試通過。既有資料庫升級與全新資料卷 Compose 驗證均通過；查詢前後 persisted approval row 相同。瀏覽器以無 Key Mock 確認員工 A/B 情境，模型 API 請求數與費用為 0。

### Phase 2 後續未完成範圍

- [ ] 為聊天紀錄及此單一示範簽核單以外的受保護業務資料建立資料存取，並依登入者隔離本人資料與拒絕跨使用者讀取。
- [ ] 依未來業務資料與授權契約補上本人資料及越權資料拒絕測試；Ticket 03 的登入身份及 Ticket 04 的單筆簽核查詢不代表其他業務資源已完成授權。
- 預期檔案：業務資料 persistence、API 資源授權、測試與必要遷移。
- 驗收：驗證未登入、本人的持久化資料與越權資料拒絕；此工作不屬於 Ticket 03 或 Ticket 04。

## Phase 3：文件知識庫與 RAG

- [ ] 限制上傳文件格式、大小和儲存位置，並建立文字、Markdown 與文字型 PDF 的擷取與管理流程。Ticket 05、06 仍只使用內嵌的固定 Markdown，沒有文件上傳或管理功能。
- [ ] 為上傳文件建立分塊、向量索引、更新與刪除流程；Ticket 05、06 只在啟動時重建固定集合，Ticket 06 以單一交易一併重建共同及主管限定集合。
- [x] 固定知識問答範圍在檢索前授權：Ticket 05 的共同集合包含五個 chunk；Ticket 06 將一個主管限定 chunk 放在獨立固定集合，依目前資料庫角色在 SQL 查詢中、pgvector 排序與 `LIMIT` 前限制集合範圍。
- [ ] 建立規格要求的 20 題 RAG 評估資料及結果記錄。
- 預期檔案：文件 API、擷取與索引服務、文件管理頁、測試及評估資料。
- 驗收：涵蓋正常引用、無答案、文件權限拒絕、文件更新與刪除。

### Ticket 05：預載 Markdown 問答與來源

- [x] PostgreSQL `17.12` 使用 pgvector `0.8.7`；migration 建立 `KnowledgeChunks` 與 `vector(6)`。固定版本 `2026-11-01` 的《出差管理辦法》與《資訊安全規範》以本機六維詞彙示範向量寫入 SQL 集合。
- [x] Development 示範 API 啟動時以交易重建固定集合；重建兩次不重複資料，既有五個身份及簽核資料保留。API 的 `mode=knowledge` 使用目前有效的 `Employee`、`Manager`、`Admin` 角色；匿名回 `401`，沒有有效角色回 `403`。一般 Mock 聊天仍可匿名使用。
- [x] 知識問答回傳 Mock 答案及本次檢索的文件、章節、版本、Chunk ID、短引用；無依據時明確說明資料不足且 `sources` 為空。不呼叫外部 LLM 或 Embedding API。
- [x] Main 驗證後端 105 項測試通過、Release 建置 0 警告／0 錯誤及格式檢查；前端 13 項測試、建置與型別檢查通過。全新資料卷與既有資料卷 image 升級、兩次索引重建、匿名／無角色 HTTP 拒絕，以及桌面 `1280×720`、行動 `390×844` 瀏覽器操作均通過。沒有真實模型 API 請求或費用。
- 驗證環境：PostgreSQL `17.12`、pgvector `0.8.7`、.NET SDK `10.0.403`、Node.js `22.14.0`／npm `10.9.2`。
- Ticket 05 驗收只涵蓋固定共同可讀內容；Ticket 06 僅加入固定主管限定範圍。一般文件上傳／管理、可配置的文件 ACL 與評估集仍待後續實作。

### Ticket 06：主管文件的檢索權限

- [x] 主管 `manager-a` 與同屬 Engineering 的 `employee-a` 可問同一問題；主管和 `admin` 可讀取固定主管限定文件，員工不能從檢索結果取得該文件。
- [x] 依目前資料庫角色，在 SQL 查詢中先限制兩個分開的固定集合，再執行 pgvector 排序與 `LIMIT`。共同集合維持五個 `vector(6)` chunk；主管限定集合只有一個 `vector(6)` chunk；兩者在啟動時由同一交易重建。
- [x] 員工無可讀依據時回覆一般資料不足訊息「依目前可用資料無法確認。」且 `sources` 為空；瀏覽器切換可見身份會清除舊回答與引用。匿名／登出後仍為 `401`，無角色仍為 `403`，一般匿名 Mock 聊天仍可用。
- [x] 驗證後端完整測試 109/109、聚焦測試 24/24；Release 建置 0 警告、0 錯誤及格式檢查通過；前端 13 項測試、建置與型別檢查通過。HTTP、瀏覽器、隔離的新 Compose 資料卷、既有資料升級、兩次索引重建及 Ticket 05 downgrade／Ticket 06 restore 均通過，既有資料保持一致。沒有 schema migration、新相依套件、外部模型／Embedding 呼叫或費用。
- Ticket 05 downgrade 維持只查共同集合；一般 Mock 不變。獨立審查與驗收狀態以 Ticket 06 的驗收紀錄為準。

### Ticket 07：明確選用 OpenAI 知識問答（歷史供應商）

- [x] 聊天與知識問答預設 Mock；切換模式或登入身份會重設為 Mock。只有使用者明確選取 OpenAI 並送出才可能呼叫外部服務。
- [x] 一般聊天使用 `OPENAI_API_KEY` 與 `OPENAI_MODEL`；知識問答另使用 `OPENAI_EMBEDDING_MODEL`，只接受 `text-embedding-3-small` 或 `text-embedding-3-large`，向量維度固定 256。Compose 僅將 embedding 設定注入 API，不傳給 Web。
- [x] Embeddings 請求只包含問題與本次授權可讀且缺向量的片段；Responses 以使用者問題為輸入，提示只附本次檢索到的授權片段。引用來自資料庫；沒有依據時略過文字生成。衍生向量快取依模型與 chunk 隔離，索引重建時連鎖清除；啟動／重建不呼叫外部服務。
- [x] 驗證後端 191/191、聚焦 82/82；Release 建置 0 警告、0 錯誤及 format PASS；前端 14/14、build/type PASS。Compose Ticket 06 升級、兩次索引重建與實際 UI 操作通過；既有帳號、簽核及 Mock 不變，缺少 Key 回 `503 openai_not_configured` 並可切回 Mock，`401`／`403` 維持標準 JSON。
- 本節描述 Ticket 07 當時的 OpenAI 接線與驗收；目前 Gemini 就緒流程見 D-011。接線以測試替身驗證，真實服務未實測；使用 Mock 的模型 API 呼叫與費用為 0。

### Gemini 供應商接線（歷史完成記錄）

- 此前的 Gemini 版本採用明確選取流程：Mock 為預設，只有選取 Gemini 後送出才呼叫外部服務。該行為已由 D-011 取代，僅保留作為歷史驗收範圍。
- 歷史設定使用 `GEMINI_API_KEY`、預設文字模型 `gemini-3.1-flash-lite` 與 Embeddings 模型 `gemini-embedding-2`（768 維）。Compose 僅將設定傳給 API。
- 歷史版本保留 PostgreSQL schema、身份、簽核資料及知識文件授權；新增獨立的 `GeminiKnowledgeEmbeddings` 衍生快取表。相關 migration 與資料維護結果是當時版本的記錄，不是 D-011 新流程的驗證。
- 歷史驗收記錄：後端 200/200、聚焦 147/147；Release 無警告／錯誤、格式檢查通過；前端 14/14、建置與型別檢查通過。當時未呼叫真實 Gemini API；測試替身及 Compose 情境只證明當時版本行為。

## Phase 4：Tool Calling 與受控 Workflow

- [ ] 將 Ticket 04 已獨立驗證的唯讀簽核 API 接入白名單 AI 工具。
- [ ] 提供經授權的本人員工資料查詢。
- [ ] 申請流程先產生草稿，使用者確認後才透過業務 API 提交。
- [ ] 驗證工具白名單、身份、參數、拒絕路徑、重複提交與冪等性。
- 預期檔案：模擬業務 API、工具註冊與執行、Workflow、前端確認流程與測試。
- 驗收：權限拒絕不可被 Prompt 繞過，未確認草稿不產生正式資料。

## Phase 5：作品集化、品質與文件

- [ ] 補齊架構、資料流程、RAG、Tool Calling、API 與 Demo 說明。
- [ ] 加入不需正式 API Key 的 CI 建置與測試。
- [ ] 完成操作記錄、成本與用量限制的必要檢查，不記錄 Key 或敏感內容。
- [ ] 依完整範圍準備作品 Demo 與可重現啟動指引。
- 預期檔案：`docs/`、CI workflow、README、必要觀測程式碼與測試。
- 驗收：乾淨環境可依文件啟動完整已批准功能，所有 build/test 結果均有實際證據。


## 目前產品流程變更（D-011）

- [x] 後端以固定合成請求驗證 Gemini 文字生成及 Embeddings；不使用身份、員工或知識文件資料。
- [x] 新增唯讀 `GET /api/setup/gemini` 與接受 `{}` 的 `POST /api/setup/gemini` 重試操作；回應不包含 Key。`ready`／`checking` 時 `code`、`message` 為 null；`blocked` 回安全錯誤資訊。
- [x] 未完成驗證時，保留設定狀態與 `/health/live`；一般頁面與聊天 API 不可使用，前端不提供 Mock 模式。
- [x] 通過驗證後，一般聊天和知識問答預設使用 Gemini，並沿用現有登入、角色授權、引用來源及簽核行為。
- [x] `.env` 僅傳入 API，Gemini 設定於 API 啟動時讀取並固定。修改設定後，原生模式需重啟 API；Compose 模式需重建 API、重啟 Web，並從瀏覽器確認同源 `/health/live` 回 `200` 後再重試。此流程保留 `.env`、PostgreSQL volume 與既有密碼。API readiness 共用同一個進行中的 probe；每次總逾時 20 秒，失敗後 30 秒才可再次重試，成功狀態會快取且不重複 probe。
- [x] 後端測試 225/225、0 項略過（含隔離 PostgreSQL、Gemini 假服務、無效 Key／模型字元格式、ready 知識問答與安全錯誤／恢復）、Vue 測試 27/27、型別檢查與建置通過。
- [x] 桌面及 390×844 行動瀏覽器以假 Gemini 與真實 pgvector 驗證登入、兩次獨立回覆、行內展開引用、同部門不同角色的檢索權限、切換身份後清除回答與來源、鍵盤操作、無水平溢位及無相關主控台錯誤。
- [x] 全新一次性 Git clone 依 README 使用空 Key `.env`、空 PostgreSQL volume；實際 API／Web 映像建置並啟動，API 網路不通外網。API 重建後 Docker DNS 直連新 API 回 `200`，Nginx 仍用快取舊位址回 `502`；執行 `docker compose restart web` 後，同源 `/health/live` 回 `200`。設定 GET／POST 回 no-store 安全 `blocked`，未指定 provider、`mock`、`gemini` 的聊天請求均回 `503`。未呼叫真實 Gemini API。
