# Operations 後端

需要 .NET 11 SDK 與 SQL Server。API 和 Worker 是兩個獨立程序，共用同一個 Operations 資料庫。兩個網站位於工作區根目錄的 `react`。

## 本機開發

在本目錄開啟 PowerShell。把 `ConnectionStrings__Operations` 設為已核對的專用開發資料庫，並從本機機密設定或程序環境提供 `Operations__DemoPassword`（至少 12 個字元）。展示帳號共用該次初始化設定的密碼。需要產生可供審查的 SQL 時，使用 `--migration-script`。

```powershell
dotnet run --project src/Operations.Api -- --migrate
dotnet run --project src/Operations.Api -- --seed
dotnet run --project src/Operations.Api -- --urls http://127.0.0.1:5080
```

Migration 可能建立資料庫及資料表。Seed 寫入虛構帳號、案件和摘要，可重跑。修改環境中的展示密碼後，既有帳號會繼續使用初始化時的密碼。

在另一個終端使用同一個開發資料庫啟動 Worker。

```powershell
dotnet run --project src/Operations.Worker
```

在兩個 React 專案各自設定 `VITE_OPERATIONS_API=true`。由於登入及防偽 Cookie 使用 Secure，Vite 開發站以 HTTPS 啟動。將 `OPERATIONS_DEV_TLS_PFX` 設為本機已信任的 localhost PFX 憑證路徑，透過程序環境提供 `OPERATIONS_DEV_TLS_PASSWORD`，再執行 `npm run dev`。可以用 `dotnet dev-certs https` 匯出供本機使用的 PFX，將檔案留在工作區之外。

Vite 預設把 `/api` 轉送到 `http://127.0.0.1:5080`，可用 `VITE_OPERATIONS_PROXY_TARGET` 覆蓋。正式環境在建置時啟用同一旗標，由 HTTPS 反向代理設定同源 `/api`。若代理與 API 分開部署，可透過 `Operations__TrustedProxies__0` 等環境變數提供代理 IP。省略旗標可啟動原本的 mock 展示模式。

會員帳號為 `member1`、`member2`。營運帳號為 `operator`、`reviewer1`、`reviewer2`。本版以 ASP.NET Core Identity 的 `PasswordHasher<T>`、獨立 Cookie scheme 和 API 角色政策管理展示身分。

## 驗證

先以兩個帳號比對同一筆活動，並核對會員只能讀取自己的資料。停掉 Worker 後由兩位 reviewer 同時送出同一筆 pending 案件，預期一筆成功、一筆 `409`，儀表板維持原有摘要。重啟 Worker，確認摘要追上且該事件只減一筆。完整條件記於 [驗收清單](plan.md) 與 [變更驗證案例](.agents/skills/project-change-review/references/risk-checks.md)。
