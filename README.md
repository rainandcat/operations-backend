# Operations Backend

[![Backend CI](https://github.com/rainandcat/operations-backend/actions/workflows/ci.yml/badge.svg)](https://github.com/rainandcat/operations-backend/actions/workflows/ci.yml)

一個供會員站與營運站共用的 .NET 11 後端。核心案例是兩位審核員同時處理同一件案件，以及背景服務停機後如何補上儀表板統計。

[API 文件](docs/api.md) · [展示流程與設計問答](docs/interview.md) · [SQL Server 整合測試](tests/Operations.IntegrationTests/OperationsTests.cs) · [驗收清單](plan.md)

| 入口 | 可展示的操作 |
| --- | --- |
| react-operations-client | 會員登入、錢包、活動明細、通知與跨帳號資料隔離 |
| react-operations-manager | 客戶搜尋、活動核對、審核決策與儀表板 |
| Operations.Worker | 從 SQL Server Outbox 領取事件、重試、去重及更新摘要 |

兩個 React 專案各自獨立，未設定旗標時使用 Mock。這個儲存庫包含後端、資料庫 migration 和測試。展示帳戶及交易資料均為虛構，公開市場行情由瀏覽器直連 Binance。

[會員站原始碼](https://github.com/rainandcat/react-operations-client) · [營運站原始碼](https://github.com/rainandcat/react-operations-manager) · [會員站展示](https://react-operations-client.vercel.app/?mode=demo) · [營運站展示](https://react-operations-manager.vercel.app/login)

兩個公開展示預設使用獨立的 Mock 資料。要看同一個審核結果如何同時影響會員通知與營運儀表板，請使用本機整合環境。

## 快速啟動

需要 Docker Compose v2 與可執行 SQL Server 2022 的 Linux 容器環境。以下 PowerShell 指令只在首次使用時建立本機 `.env`。啟動 SQL Server 容器會接受該映像的授權條款。這份組態使用 Developer 版、共用 sa 連線和開發文件，限本機展示。

```powershell
if (-not (Test-Path .env)) {
    @(
        "MSSQL_SA_PASSWORD=Sql!9$([guid]::NewGuid().ToString('N'))"
        "DEMO_PASSWORD=App!9$([guid]::NewGuid().ToString('N'))"
    ) | Set-Content .env -Encoding ascii
}
docker compose up --build -d
docker compose ps -a
Invoke-RestMethod http://127.0.0.1:5080/health/ready
```

SQL 健康檢查通過後，init 執行 migration 和 seed，結束碼 0 代表成功。API 和 Worker 隨後啟動。若 API 尚在啟動，數秒後再查 readiness。可開啟 [Swagger UI](http://127.0.0.1:5080/swagger/index.html) 檢視端點。

| 帳號 | 權限 |
| --- | --- |
| member1 到 member12 | 僅本人資料 |
| operator | 儀表板、客戶與活動查詢 |
| reviewer1、reviewer2 | 另可查閱及決定審核案件 |

展示登入密碼為本機 `.env` 的 DEMO_PASSWORD。請保留該檔案，勿上傳。重跑 seed 不會重設密碼或覆蓋決策。新資料庫有 12 位客戶、75 筆活動、25 則通知及 15 件案件，其中 7 件待審。舊版展示庫重跑 seed 時會補入擴充資料，保留原有決策與未消費事件。

```powershell
docker compose logs --tail 30 api worker
docker compose stop worker
docker compose start worker
docker compose down
```

`down` 保留 SQL 資料卷。容器重建後可能需要重新登入。若連接埠衝突可在 .env 設定 API_PORT，並同步調整前端代理目標。

## 架構與資料模型

```mermaid
flowchart LR
    C[React 會員站] -->|/api/v1/client| A[ASP.NET Core API]
    M[React 營運站] -->|/api/v1/manager| A
    A -->|EF Core| D[(SQL Server)]
    W[.NET Worker] -->|領取 Outbox 並更新摘要| D
    C -->|REST / WebSocket| B[Binance]
```

```mermaid
erDiagram
    Users ||--o| Customers : owns
    Customers ||--o{ WalletBalances : holds
    Customers ||--o{ Activities : records
    Customers ||--o{ Notifications : receives
    Customers ||--o{ ReviewCases : concerns
    Users o|--o{ ReviewCases : decides
    ReviewCases ||--o| OutboxEvents : emits
    OutboxEvents ||..o| ProcessedEvents : same_event_id
    OutboxEvents }o..|| DashboardSummary : updates
    ReviewCases {
        string Id PK
        string CustomerId FK
        string ReviewerId FK
        string Status
        datetimeoffset ReviewedAt
    }
    OutboxEvents {
        guid Id PK
        string ReviewCaseId FK,UK
        string Kind
        datetimeoffset ProcessedAt
        int FailureCount
        datetimeoffset NextAttemptAt
        datetimeoffset DeadLetteredAt
        string LastErrorType
    }
    ProcessedEvents {
        guid Id PK
        datetimeoffset ProcessedAt
    }
    DashboardSummary {
        int Id PK
        int PendingReviewCount
        datetimeoffset UpdatedAt
    }
```

虛線代表程式中的邏輯關聯。ProcessedEvents 以事件 ID 去重，DashboardSummary 使用單一摘要列。

## 審核如何保持一致

```mermaid
sequenceDiagram
    participant R as Reviewer
    participant A as API
    participant S as SQL Server
    participant W as Worker
    R->>A: POST decision
    A->>S: BEGIN + UPDATE WHERE Id matches AND Status is pending
    alt 更新一列
        A->>S: INSERT 通知與 ReviewDecided + COMMIT
        A-->>R: 200 決策已儲存
    else 案件已決定
        A-->>R: 409 重新查詢
    end
    W->>S: BEGIN + UPDLOCK 取得待處理事件
    opt 尚無同一事件的收據
        W->>S: 摘要減一並新增 ProcessedEvents
    end
    W->>S: 標記已處理 + COMMIT
    R->>A: GET dashboard
    A->>S: 讀取待審數與摘要時間
    A-->>R: 最新已提交摘要
```

案件決策、會員通知與事件寫入同一交易。以 R-1001 為例，送審成功後 member2 即可查到結果，member1 看不到這則通知。儀表板的待審數由 Worker 稍後更新。API 和 Worker 的 JSON 日誌可用同一事件 ID 核對。

### 失敗事件與人工重送

Worker 從到期且未隔離的事件中選最舊一筆。處理失敗時先回滾，再保存失敗次數、錯誤類別及下次重試時間。每筆事件依序等待 1、2、4、8 秒，第五次失敗後標記 DeadLetteredAt。隔離期間該筆決策仍有效，摘要有可能高於實際待審數。

升級既有環境時先停舊 Worker，套用 OutboxRetries migration，再啟動新版 API 與 Worker。舊事件的 FailureCount 預設為 0。舊 Worker 不認識隔離標記，請勿混跑。

在目標資料庫查詢隔離事件，修正根因後才重送。

```sql
SELECT Id, ReviewCaseId, FailureCount, LastErrorType, DeadLetteredAt
FROM OutboxEvents
WHERE DeadLetteredAt IS NOT NULL AND ProcessedAt IS NULL
ORDER BY DeadLetteredAt;
```

```powershell
$eventId = Read-Host '輸入已確認的隔離事件 GUID'
docker compose run --rm --no-deps worker Operations.Worker.dll --replay $eventId
docker compose logs --tail 30 worker
```

本機原始碼可用 `dotnet run --project src/Operations.Worker -- --replay $eventId`。指令只重排一筆已隔離且未處理的事件，保留原 ID，清除重試狀態並退出。正常執行的 Worker 會在下次輪詢消費。請核對處理收據與摘要。

## 從原始碼執行

需要 .NET 11 SDK 與 SQL Server。確認 localhost 的 OperationsDemo 是專用開發庫後，在 PowerShell 設定以下環境。請勿在這個模式同時啟動占用相同連接埠的 Compose API。

```powershell
$env:ConnectionStrings__Operations='Server=localhost;Database=OperationsDemo;Integrated Security=True;TrustServerCertificate=True'
$env:Operations__DemoPassword=[System.Net.NetworkCredential]::new('', (Read-Host '輸入至少 12 字元的展示密碼' -AsSecureString)).Password
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet build Operations.slnx
dotnet run --project src/Operations.Api -- --migrate
dotnet run --project src/Operations.Api -- --seed
dotnet run --project src/Operations.Api -- --urls http://127.0.0.1:5080
```

另一個終端設定同一個 ConnectionStrings__Operations，再執行 `dotnet run --project src/Operations.Worker`。若只要檢閱 SQL，使用 `dotnet run --project src/Operations.Api -- --migration-script`。

## 連接兩個 React 網站

先在[會員站整合分支](https://github.com/rainandcat/react-operations-client/tree/integration/operations-http)與[營運站整合分支](https://github.com/rainandcat/react-operations-manager/tree/integration/operations-http)使用 `git switch integration/operations-http`。兩站各自設 `VITE_OPERATIONS_API=true`，使用已信任的 localhost HTTPS PFX 憑證。設定 `OPERATIONS_DEV_TLS_PFX` 與 `OPERATIONS_DEV_TLS_PASSWORD` 後執行 `npm run dev`。憑證放在工作區之外，可使用 `dotnet dev-certs https` 匯出。

Vite 將同源 /api 轉送到 `http://127.0.0.1:5080`，可用 `VITE_OPERATIONS_PROXY_TARGET` 覆蓋。登入及防偽 Cookie 要求 Secure，請從 HTTPS 網站操作。若 Docker Desktop 使用其他代理來源，將 .env 的 PROXY_IP 設為已確認的代理 IP。自行部署時透過 Operations__TrustedProxies__0 等設定指定可信代理。

### 瀏覽器整合演練

在兩站分別完成 `npm ci`，營運站安裝 Playwright Chromium。設定前述 PFX 絕對路徑和密碼後，在後端根目錄執行下列命令。參數是包含兩個 React 資料夾的目錄。需要 Node.js 22、Docker 及可用的 15890、15901、15902 連接埠。若已啟動同子網路的展示環境，先在該環境執行 `docker compose down` 保留資料卷。

```powershell
node scripts/browser-demo.mjs ../../../react
```

腳本以隨機專案名稱和密碼建立一次性 SQL Server 環境。兩個瀏覽器工作階段同時提交 R-1001，核對 200 和 409、會員通知、Worker 恢復與同 ID 重送，結束時移除本次容器和資料卷。腳本只對這個臨時資料庫重設處理標記。

## 自動化驗證

```powershell
dotnet test Operations.slnx -c Release
```

測試以 WebApplicationFactory 執行 API，預設透過 Windows 驗證連接 localhost 的 SQL Server，需建立及刪除測試資料庫的權限。也可透過環境變數 OPERATIONS_TEST_SQL 提供本機測試伺服器連線。每例覆寫資料庫名稱為 OperationsTests_ 加隨機 GUID，結束時只清除該庫。測試不使用 Compose 的 OperationsDemo。

| 案例 | 核對內容 |
| --- | --- |
| 初始化、文件及健康檢查 | migration 與 seed 重跑、Swagger、OpenAPI、live 與 ready |
| 會員及員工 | Cookie 隔離、活動金額、跨帳號 404、登出、角色與防偽 |
| 查詢 | 同時間依 ID 分頁、空結果、非法參數 |
| 同案併發 | 一筆 200、一筆 409、唯一事件、重新登入後決策一致 |
| 寫入故障 | Outbox 寫入失敗時案件回滾，恢復後可重試 |
| 升級與隔離 | 舊事件可消費，第五次失敗後其他事件繼續處理，修復後可重送一次 |
| 消費故障 | 收據失敗時摘要回滾，重送同一事件只扣一次 |

[GitHub Actions](.github/workflows/ci.yml) 在 push、pull request 或手動觸發時建置 Release，啟動隔離的 SQL Server 容器，執行測試並上傳 TRX。
