# Operations Backend

**Operations Platform · Review API & Background Worker**

Two reviewers submit a decision for the same case. One receives HTTP 200, the other HTTP 409. The member can read the result while the Worker is offline, and the pending review count catches up when it resumes.

兩名審核員同時處理同一案件，一人收到 HTTP 200，另一人收到 HTTP 409。Worker 停機時會員仍可查到結果，待審數在 Worker 恢復後補上。

[API reference](docs/api.md) · [Interview walkthrough](docs/interview.md) · [SQL Server integration tests](tests/Operations.IntegrationTests/OperationsTests.cs) · [Client](https://github.com/rainandcat/react-operations-client) · [Manager](https://github.com/rainandcat/react-operations-manager)

[![Backend CI](https://github.com/rainandcat/operations-backend/actions/workflows/ci.yml/badge.svg)](https://github.com/rainandcat/operations-backend/actions/workflows/ci.yml) · `.NET 11` `EF Core` `SQL Server 2022` `Docker Compose`

```mermaid
flowchart TD
    A["Reviewer A"] --> U{"Conditional update of pending case"}
    B["Reviewer B"] --> U
    U -->|Already decided| F["HTTP 409 · reload case"]
    U -->|Changed one row| T["Write decision, member notification and Outbox event"]
    T -->|Write fails| R["Roll back all three"]
    T -->|Commit one SQL transaction| P["HTTP 200 · decision saved"]
    P --> N["Member can read notification"]
    P --> W["Worker claims committed event"]
    W -->|Consumed| S["Write receipt, pending count and processed marker together"]
    W -->|Attempts 1–4 fail| X["Schedule retry after 1, 2, 4 or 8 seconds"]
    X --> W
    W -->|Attempt 5 fails| D["Isolate event"]
```

The [browser walkthrough](scripts/browser-demo.mjs) uses a fresh local database. For R-1001, it checks one success and one conflict, a notification visible to member2 while the pending summary stays at 7, and a drop to 6 after Worker recovery. Reprocessing the same event ID leaves one receipt and the same pending count.

在全新的本機展示庫中，R-1001 提交後，member2 可讀取一則通知，待審摘要維持 7。Worker 恢復後摘要降為 6，同一事件重送後仍只有一筆收據。

## Operations Platform

| Application | Role · 角色 | Explore · 入口 |
| --- | --- | --- |
| [Client](https://github.com/rainandcat/react-operations-client) | Market dashboard and member portal · 行情與會員站 | [Fixed data](https://react-operations-client.vercel.app/?mode=demo) |
| [Manager](https://github.com/rainandcat/react-operations-manager) | Customer operations and reviews · 客戶查詢與審核 | [Demo login](https://react-operations-manager.vercel.app/login) |
| [Backend](https://github.com/rainandcat/operations-backend) | Review API and Worker · 審核 API 與背景服務 | [API reference](https://github.com/rainandcat/operations-backend/blob/main/docs/api.md) |

| Mode · 模式 | Data source · 資料來源 |
| --- | --- |
| Live market · 即時行情 | Client home reads public Binance REST and WebSocket feeds. Availability depends on connectivity. · 瀏覽器直連公開行情，受網路可用性影響。 |
| Fixed market · 固定行情 | Client `/?mode=demo` uses bundled fixtures. · 明確選用內建資料。 |
| Standalone · 公開展示 | Each React demo uses its own fictional accounts and records. · 兩站各自模擬帳戶與業務資料。 |
| Integrated · 本機整合 | Use both React integration branches with `VITE_OPERATIONS_API=true`, local ASP.NET Core, SQL Server and the Worker. · 兩站透過本機 API 共用資料，行情模式可獨立切換。 |

[Client integration branch](https://github.com/rainandcat/react-operations-client/tree/integration/operations-http) · [Manager integration branch](https://github.com/rainandcat/react-operations-manager/tree/integration/operations-http) · [Local HTTPS, proxy and walkthrough](https://github.com/rainandcat/operations-backend#%E9%80%A3%E6%8E%A5%E5%85%A9%E5%80%8B-react-%E7%B6%B2%E7%AB%99)

```mermaid
flowchart LR
    C["Client · Member"] -->|Public REST / WebSocket in live mode| B["Binance"]
    subgraph Local["Local integration"]
        API["ASP.NET Core API"] -->|Decision + notification + Outbox event| DB[("SQL Server")]
        W["Worker"] -->|Claim events and update pending count| DB
    end
    C -->|Member APIs| API
    M["Manager · Reviewer"] -->|Staff APIs| API
```

Local integration only. The API commits the member notification with the decision. The Worker updates the dashboard's pending review count later.

上圖為本機整合。API 在決策交易中寫入會員通知，Worker 稍後更新儀表板的待審數。

## Engineering decisions · 工程設計

- **Commit at the decision boundary.** The [review endpoint](src/Operations.Api/Program.cs#L114) updates only a pending case and commits the result with its notification and Outbox event. A competing decision must reload after a conflict. The pending count can lag while the committed result is already visible.
- **Deduplicate the pending-count update in SQL Server.** The [Worker](src/Operations.Worker/DashboardProcessor.cs#L54) claims a due event with an update lock. Its transaction covers the pending count, event receipt and processed marker. An event can be delivered again, and its existing receipt prevents a second decrement.
- **Isolate persistent failures.** The [retry handler](src/Operations.Worker/DashboardProcessor.cs#L20) schedules the first four retries and isolates the event on the fifth failure. Other events can continue. An isolated event can leave the pending count above the actual count until an operator fixes the cause and requeues it.

| Failure or recovery · 失敗與復原 | Expected result · 預期結果 | Evidence · 驗證入口 |
| --- | --- | --- |
| Two reviewers decide R-1001 concurrently | One HTTP 200, one 409, one event and one notification. The successful reviewer and decision are persisted. | [Concurrent decision test](tests/Operations.IntegrationTests/OperationsTests.cs#L162) |
| Outbox insert fails | Case stays pending, with no notification or event. The decision can be retried after recovery. | [Decision rollback test](tests/Operations.IntegrationTests/OperationsTests.cs#L188) |
| Worker stops and restarts | The member can read the committed notification throughout. In the fresh demo database, the summary goes from 7 to 6 after restart. | [Browser assertions](scripts/browser-demo.mjs#L79) |
| Receipt write fails | The pending count rolls back with the receipt. A later attempt can update both. | [Worker rollback and replay test](tests/Operations.IntegrationTests/OperationsTests.cs#L210) |
| Same event ID is processed again | The receipt stays unique and the pending count is unchanged. | [Replay assertions](scripts/browser-demo.mjs#L90) |
| An event keeps failing | Four scheduled delays precede isolation on the fifth failure. Other due events can continue. | [Isolation and requeue test](tests/Operations.IntegrationTests/OperationsTests.cs#L256) |
| Operator requeues a repaired event | Requeue retains the event ID and consumption creates one receipt for it. | [Replay command](#失敗事件與人工重送) · [Isolation and requeue test](tests/Operations.IntegrationTests/OperationsTests.cs#L256) |

<details>
<summary>Data model and review sequence · 資料模型與審核時序</summary>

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

</details>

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

## 失敗事件與人工重送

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

測試以 WebApplicationFactory 執行 API，預設透過 Windows 驗證連接 localhost 的 SQL Server，需建立及刪除測試資料庫的權限。也可將 `OPERATIONS_TEST_SQL` 設為隔離的本機 SQL Server 連線。每例覆寫資料庫名稱為 OperationsTests_ 加隨機 GUID，結束時只清除該庫。測試不使用 Compose 的 OperationsDemo。

Additional integration coverage · 其他整合驗證

| 案例 | 核對內容 |
| --- | --- |
| [初始化](tests/Operations.IntegrationTests/OperationsTests.cs#L84)、[文件及健康檢查](tests/Operations.IntegrationTests/OperationsTests.cs#L98) | migration 與 seed 重跑、Swagger、OpenAPI、live 與 ready |
| [會員](tests/Operations.IntegrationTests/OperationsTests.cs#L109)及[員工](tests/Operations.IntegrationTests/OperationsTests.cs#L145) | Cookie 隔離、活動金額、跨帳號 404、登出、角色與防偽 |
| [查詢](tests/Operations.IntegrationTests/OperationsTests.cs#L129) | 同時間依 ID 分頁、空結果、非法參數 |
| [升級](tests/Operations.IntegrationTests/OperationsTests.cs#L239) | Migration 保留未處理事件，新版 Worker 可繼續消費 |

[GitHub Actions](.github/workflows/ci.yml) 在 push、pull request 或手動觸發時建置 Release，啟動隔離的 SQL Server 容器，執行測試並上傳 TRX。

完整開發驗收請參考 [專案驗收清單](plan.md)。
