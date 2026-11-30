# 企業 AI 助理（Enterprise AI Assistant）

一套可在本機執行的企業 AI 助理。員工可以用 Gemini 查詢預載的內部規章，並從回答下方核對原文。專案也提供一般聊天、角色權限及唯讀簽核查詢 API。

![米白底的知識問答工作台，橄欖綠提問框下方顯示住宿費回答與可展開的參考來源，右下角是深綠色送出按鈕](docs/images/knowledge-workbench.jpg)

*以「國內出差住宿費最高可以報多少？」為例，回答下方附有《出差管理辦法》的來源。畫面使用本機測試替身拍攝。*

## 主要功能

- **Gemini 啟動驗證**　後端先確認文字生成與 Embeddings 均可使用，才開放聊天。尚未設定或驗證失敗時，工作台顯示設定引導。
- **一般聊天**　直接向 Gemini 提問，適合一般知識或技術問題。
- **企業知識問答與引用**　登入後，可查詢角色允許存取的預載文件。展開回答下方的參考來源，可查看文件名稱、章節、版本、原文摘錄及 Chunk ID。
- **身分與唯讀簽核**　提供員工、主管及管理員示範帳號。透過 API 查詢本人簽核單的狀態與目前關卡。

## 知識問答用哪些資料

原始資料是 [`Knowledge/Documents` 目錄](src/EnterpriseAI.Infrastructure/Knowledge/Documents/)下的三份示範 Markdown。啟動時，系統會將文件按章節切成片段，匯入本機 PostgreSQL 供檢索。

| 原始文件 | 內容 | 可查詢身分 |
| --- | --- | --- |
| [出差管理辦法](src/EnterpriseAI.Infrastructure/Knowledge/Documents/出差管理辦法.md) | 國內住宿費上限、高鐵交通費核銷、出差申請 | 已登入的示範帳號 |
| [資訊安全規範](src/EnterpriseAI.Infrastructure/Knowledge/Documents/資訊安全規範.md) | 帳號與 API Key、內部資料存取權限 | 已登入的示範帳號 |
| [主管專用人事規定](src/EnterpriseAI.Infrastructure/Knowledge/Documents/主管專用人事規定.md) | 主管人事例會頻率 | 主管、管理員 |

知識問答先依身分限制可讀範圍，將問題與尚未建立向量的可讀片段送給 Gemini Embeddings，再由本機 pgvector 找出相關片段。Gemini 依這次檢索到的內容作答，引用摘錄取自本機文件。找不到可用依據時會回覆「依目前可用資料無法確認。」一般聊天則交由 Gemini 使用模型本身的知識回答。簽核資料由獨立的唯讀 API 查詢。

## 使用技術

| 層面 | 技術 |
| --- | --- |
| 前端 | Vue 3、TypeScript、Vite |
| 後端與身分驗證 | ASP.NET Core（.NET 10）、ASP.NET Core Identity、OpenAPI |
| 文字生成與向量 | Gemini Developer API，預設 `gemini-3.1-flash-lite` 與 `gemini-embedding-2` |
| 資料存取 | EF Core、Npgsql、PostgreSQL 17、pgvector 0.8.7 |
| 本機環境 | Docker Compose、Nginx |
| 自動化測試 | xUnit、ASP.NET Core 整合測試、Node.js 內建測試工具 |

## 本機啟動與停止

將專案 clone 到本機後，以下指令都在專案根目錄執行。需要 Docker 與 Docker Compose、OpenSSL，以及可用的 `8080` 和 `5070`。首次建置需要網路下載映像與套件。

### 首次設定

執行以下 POSIX shell 指令建立 `.env` 與六組本機密碼，適用 macOS、Linux、Git Bash 或 WSL。已有 `.env` 時請直接沿用，指令也會保護既有檔案。

```sh
(
  set -eu
  umask 077
  if [ -e .env ]; then
    printf '%s\n' '.env already exists; leaving it unchanged.' >&2
    exit 1
  fi

  postgres_password=$(openssl rand -hex 32)
  employee_a_password=$(openssl rand -hex 32)
  employee_b_password=$(openssl rand -hex 32)
  manager_a_password=$(openssl rand -hex 32)
  manager_b_password=$(openssl rand -hex 32)
  admin_password=$(openssl rand -hex 32)

  set -C
  {
    printf 'WEB_HOST_PORT=8080\nAPI_HOST_PORT=5070\n'
    printf 'POSTGRES_PASSWORD=%s\n' "$postgres_password"
    printf 'DEMO_EMPLOYEE_A_PASSWORD=T03!z9-%s\n' "$employee_a_password"
    printf 'DEMO_EMPLOYEE_B_PASSWORD=T03!z9-%s\n' "$employee_b_password"
    printf 'DEMO_MANAGER_A_PASSWORD=T03!z9-%s\n' "$manager_a_password"
    printf 'DEMO_MANAGER_B_PASSWORD=T03!z9-%s\n' "$manager_b_password"
    printf 'DEMO_ADMIN_PASSWORD=T03!z9-%s\n' "$admin_password"
    printf 'GEMINI_API_KEY=\nGEMINI_MODEL=\nGEMINI_EMBEDDING_MODEL=\n'
  } > .env
)
```

在本機編輯 `.env`，將自己的 Key 填到 `GEMINI_API_KEY`。模型欄位留白即可使用預設值。Key 由後端讀取，`.env` 已列入 `.gitignore`。啟動驗證會向 Gemini 送出固定合成請求。啟動驗證與之後的問答都會使用 Google 專案的額度，費用依模型與專案方案而定。[取得 Gemini API Key](https://aistudio.google.com/docs/api-key) · [官方定價](https://aistudio.google.com/docs/pricing) · [速率限制](https://aistudio.google.com/docs/rate-limits)

### 啟動

```sh
docker compose up --build -d
docker compose ps
curl -fsS --retry 12 --retry-connrefused --retry-delay 1 http://127.0.0.1:8080/health/live
```

首次啟動會套用資料庫 migration、建立示範帳號並匯入知識文件。健康檢查回應後，開啟[企業 AI 助理](http://127.0.0.1:8080/)，等畫面顯示「Gemini 已連線」。登入密碼請對照本機 `.env`。

| 登入名稱 | 密碼變數 | 用途 |
| --- | --- | --- |
| `employee-a` | `DEMO_EMPLOYEE_A_PASSWORD` | 工程部員工，查共同知識及本人簽核 |
| `employee-b` | `DEMO_EMPLOYEE_B_PASSWORD` | 財務部員工，驗證跨部門查詢被拒 |
| `manager-a` | `DEMO_MANAGER_A_PASSWORD` | 工程部主管，查主管限定文件 |
| `manager-b` | `DEMO_MANAGER_B_PASSWORD` | 財務部主管，查主管限定文件 |
| `admin` | `DEMO_ADMIN_PASSWORD` | 管理員，查主管限定文件 |

### Gemini 驗證與故障排查

![米白底的 Gemini API Key 驗證頁，中央有深綠色圖示及重新驗證按鈕](docs/images/gemini-setup.jpg)

*尚未設定 Key 時的畫面。請在後端設定 `GEMINI_API_KEY`。*

如果修改了 `.env` 的 Key 或模型，重建 API 容器並重啟 Web，讓後端重新載入設定並讓 Nginx 連到新容器。

```sh
docker compose up --build -d api
docker compose restart web
curl -fsS --retry 12 --retry-connrefused --retry-delay 1 http://127.0.0.1:8080/health/live
```

同源健康檢查回應 HTTP `200` 後，回頁面確認狀態。要使用後端現有設定再次驗證，可按「重新驗證」。檢查狀態的 API 為 `GET /api/setup/gemini`，會回傳 `checking`、`ready` 或 `blocked`。如果啟動有問題，可查看 API 記錄，按 `Ctrl+C` 結束追蹤。

```sh
docker compose logs -f api
```

### 停止與再次啟動

```sh
docker compose down
docker compose up -d
```

第一行停止服務並移除容器與網路，第二行用於下次啟動。保留 `.env` 與 PostgreSQL 資料卷，即可沿用原資料及登入密碼。Web 與 API 預設只對本機開放，埠可透過 `WEB_HOST_PORT` 和 `API_HOST_PORT` 調整。資料庫留在 Compose 內部網路。

## 手動驗證

1. **一般聊天。** 看到「Gemini 已連線」後，選「一般聊天」，輸入「什麼是冪等性？」確認可收到回答。
2. **知識問答與來源。** 用 `employee-a` 登入，選「知識問答」，問「國內出差住宿費最高可以報多少？」確認回答提到每晚上限 2,500 元，並展開《出差管理辦法》核對原文。
3. **角色權限。** 用 `manager-a` 登入後問「主管人事例會多久舉行一次？」可查到每月一次及主管專用文件的引用。切換為 `employee-a`，再問同一題，應得到資料不足的回覆。
4. **唯讀簽核 API。** 登入 `employee-a` 後，在同一個瀏覽器開啟[示範簽核單 PR20260038](http://127.0.0.1:8080/api/approvals/PR20260038)，應回傳 HTTP `200` 和目前的簽核狀態。切換為 `employee-b` 後重開該網址，應回 `403` 與 `approval_access_denied`。登出後應回 `401` 與 `authentication_required`。

API 規格可查看 [OpenAPI JSON](http://127.0.0.1:8080/openapi/v1.json)。保持 `GEMINI_API_KEY` 空白也能啟動容器、查看健康檢查與驗證頁，但聊天會維持鎖定。

## 自動化測試

需要 .NET SDK 10、Node.js `>=22.12.0 <23` 與 npm `>=10.9.0`。自動化測試不需要 Gemini API Key，也不會發出真實模型請求。以下指令都在專案根目錄執行。

```sh
dotnet build EnterpriseAI.slnx
dotnet test EnterpriseAI.slnx
npm --prefix web ci
npm --prefix web test
npm --prefix web run build
```

### 執行含 PostgreSQL／pgvector 的完整後端測試

未設定 `ENTERPRISE_AI_TEST_CONNECTION` 時，資料庫整合案例會跳過。若要完整執行，先啟動獨立的測試資料庫，避免整合測試的 migration 變更展示資料。這組指令使用本機 `15432`。

```sh
docker run --rm -d --name enterprise-ai-assistant-test-db \
  -p 127.0.0.1:15432:5432 \
  -e POSTGRES_DB=enterprise_ai_test \
  -e POSTGRES_USER=enterprise_ai_test \
  -e POSTGRES_PASSWORD=local-test-only \
  pgvector/pgvector:0.8.7-pg17-bookworm

docker exec enterprise-ai-assistant-test-db \
  pg_isready -h 127.0.0.1 -U enterprise_ai_test -d enterprise_ai_test
```

等 PostgreSQL 顯示 `accepting connections` 再執行測試，完成後停止測試容器。

```sh
ENTERPRISE_AI_TEST_CONNECTION='Host=127.0.0.1;Port=15432;Database=enterprise_ai_test;Username=enterprise_ai_test;Password=local-test-only' \
  dotnet test EnterpriseAI.slnx

docker stop enterprise-ai-assistant-test-db
```

## 直接執行 API 與 Vue

開發時也可直接執行兩個服務。先備妥 PostgreSQL 17 與 pgvector，並將 `ConnectionStrings__EnterpriseAi`、`GEMINI_API_KEY` 和上述五個示範帳號密碼設定到 API 執行環境。`GEMINI_API_KEY` 也可用 `dotnet user-secrets set "GEMINI_API_KEY" "<your-key>" --project src/EnterpriseAI.Api` 存成該專案的本機 .NET User Secret。

在第一個終端機啟動 API。PowerShell 使用 `$env:ASPNETCORE_ENVIRONMENT = 'Development'` 和 `$env:DemoAuth__Enabled = 'true'` 設定同名變數，再執行 `dotnet run`。

```sh
ASPNETCORE_ENVIRONMENT=Development DemoAuth__Enabled=true \
  dotnet run --project src/EnterpriseAI.Api --no-launch-profile --urls http://127.0.0.1:5070
```

第二個終端機啟動 Vue，瀏覽器開啟 [http://127.0.0.1:8080](http://127.0.0.1:8080/)。Vite 會把 API 與健康檢查轉送至 `5070`。在兩個終端機各按 `Ctrl+C` 即可停止。

```sh
npm --prefix web ci
npm --prefix web run dev
```
