# Operations 後端規劃

實作方向已確認。範圍以 react-operations-client 與 react-operations-manager 目前可操作的頁面為準。舊 Lottery 的下注、期別、開獎、結算及交易寫入均在本期範圍之外。

## 架構與資料來源

規劃採可獨立部署的 ASP.NET Core Web API 與 .NET Worker Service，共用一個 Microsoft SQL Server 資料庫，透過 EF Core SQL Server provider 存取，以 migrations 管理結構。API 依會員、營運及登入身分分區。兩個網站各自透過同源的 /api 路徑轉送至這個服務。營運查詢和會員查詢共用客戶與活動資料，依使用者身分回傳各畫面需要的欄位。

**幣安行情維持瀏覽器直連。** 現有三個交易對的行情列表、K 線與近期成交只使用公開市場資料。前端已處理 REST 快照、WebSocket 更新、限流、斷線重連以及固定展示模式。加一層 .NET 轉送會多出連線管理、部署與監控成本，對現有頁面的功能沒有直接收益。行情不寫入 SQL Server，錢包金額維持獨立資料來源。上線驗收時以目標使用地區實測連線。日後如有集中快取、歷史保存或服務端使用行情的需求，再評估後端行情服務。

### 審核決策與儀表板的一致性

API 是案件狀態的寫入端。審核請求在同一筆 SQL Server 交易內，以案件 ID 和 pending 狀態為條件更新決策、審核人與時間，並新增一筆具唯一事件 ID 的 ReviewDecided 到 OutboxEvents。提交成功才回應前端。若案件已被處理則回 409，若事件寫入失敗則整筆回滾。

Worker 輪詢 SQL Server 的 OutboxEvents。每筆事件的處理交易會鎖定待處理列，以 ProcessedEvents 的事件 ID 唯一鍵去重，對首次處理的事件原子遞減 DashboardSummary 的待審數並更新 updatedAt，最後標記事件已處理。交易中斷可重試，已提交的事件再次派送只確認處理結果。失敗重試採退避，記錄事件 ID、重試次數與最舊待處理事件的等待時間，以便展示與排查。

展示資料初始化時，以同一交易建立案件及對應的摘要基準。儀表板從摘要取得待審數和更新時間，其他唯讀統計與近期活動直接查詢。案件頁在審核成功後即可看到最新決策，儀表板顯示最近成功處理的摘要與時間，頁面開啟時定期重新取得摘要。此設計讓面試時能獨立停用 Worker，觀察事件累積及恢復過程。

## 畫面與 API 草案

下表路徑皆以 /api/v1 為前綴。列表查詢沿用目前畫面的 URL 參數與預設排序。

| 畫面或動作 | API 與行為 |
| --- | --- |
| 前後台登入、還原登入與登出 | 分別在 /client/session 和 /manager/session 提供 POST、GET、DELETE。會員回傳 accountId、displayName，員工回傳 actorId、displayName、permissions。 |
| 會員錢包總覽 | GET /client/wallet/overview，回傳帳號、顯示名稱、餘額、幣別及更新時間。 |
| 會員活動列表與明細 | GET /client/activities 和 /client/activities/{id}。支援 kind、sort、page、pageSize。從登入身分決定資料範圍。 |
| 會員通知 | GET /client/notifications，支援 kind 與分頁，回傳標題、內文、時間與 readAt。現有頁面唯讀。 |
| 前台偏好、後台語言、公開行情 | 沿用前端。主題與列表密度存於瀏覽器，後台語系沿用現有字典。 |
| 後台總覽 | GET /manager/dashboard，回傳客戶數、活動數、待審數、更新時間及近期活動。 |
| 後台客戶列表與明細 | GET /manager/customers 和 /manager/customers/{id}。支援姓名或 ID 搜尋、狀態、排序及分頁。 |
| 後台活動列表與明細 | GET /manager/activities 和 /manager/activities/{id}。支援 kind、status、sort、分頁，回傳對應 customerId。 |
| 後台審核 | GET /manager/reviews 取得案件。POST /manager/reviews/{id}/decision 接受 approve、request_info、reject，只允許具 review_cases 權限的員工操作。 |

成功回應沿用前端的 data、updatedAt。分頁另含 page、pageSize、total，排序相同時以 ID 決定順序。對外 ID 與金額沿用字串，時間使用 UTC ISO 8601。錯誤包含穩定的 code，前端依語系顯示訊息。無登入回 401、員工權限不足回 403、會員查詢他人或不存在的紀錄回 404、參數錯誤回 400、審核衝突回 409。

## SQL Server 資料模型

| 資料表草案 | 用途與約束 |
| --- | --- |
| Users、Customers | Users 保存唯一登入識別、密碼雜湊及會員或員工身分。Customers 保存會員資料、狀態、加入與最後活動時間，以唯一外鍵連結會員登入身分。 |
| WalletBalances | 每位客戶每幣別一筆餘額快照，含更新時間。以 decimal 保存，回應依畫面格式轉為字串。第一版以種子資料提供唯讀餘額。 |
| Activities | 連結客戶，保存種類、狀態、金額、幣別、發生時間。建立客戶與時間的複合索引，支援前後台查詢同一筆活動。 |
| Notifications | 連結收件客戶，保存類型、標題、內容、建立與已讀時間。依客戶與建立時間查詢。 |
| ReviewCases | 連結客戶，保存摘要、狀態、送審時間、審核時間及審核員。以單一條件更新限定只有 pending 可轉為 approved、needs_info 或 rejected，兩人同時送出僅一人成功。 |

第一版建議使用虛構種子資料，建立前後台共用的客戶、活動與案件 ID，方便從兩端驗證。兩套 mock 的帳號及紀錄不能直接假定互相對應。現有頁面只查詢錢包與活動，因此第一版的交易資料來源為種子資料，後續若要接正式資料源需另定匯入契約。

## 身分與前端整合

以 ASP.NET Core Identity 管理密碼雜湊與員工角色。兩端使用獨立的驗證 Cookie 與授權策略，Cookie 設 HttpOnly、Secure，會改動狀態的請求驗證防偽 token。後端依登入者和權限控制每個端點。operator 可查客戶與活動，reviewer 另可審核。一般會員只能讀自己的資料。

沿用目前 React Query、路由與畫面元件，將 mock API adapter 替換成 HTTP 呼叫。重新整理時經 session API 還原身分。保留前台登入後返回原頁、列表篩選和後台語言切換。審核成功後重新查詢案件與儀表板，重整頁面仍能看到已儲存的決策。

## 實作與驗證 Checklist

### 實作

- [x] 建立可分別啟停的 ASP.NET Core API 與 .NET Worker 專案。
- [x] 在使用者的 Windows 工作階段設定專用 SQL Server 開發資料庫 `localhost / OperationsDemo`。實際 API 已可登入並查詢展示資料。
- [x] 實作 API 欄位、角色權限、分頁、錯誤碼與兩端 session 契約。
- [x] 建立初始 EF Core migration 與可重複執行的展示資料初始化，涵蓋會員、operator、兩位 reviewer、各狀態案件與摘要基準。
- [x] 實作登入、登出、session 還原、會員資料隔離、營運角色授權與防偽驗證。
- [x] 實作會員錢包、活動、通知，以及後台客戶、活動、審核列表和儀表板查詢。
- [x] 實作審核條件更新與 Transactional Outbox，將案件與事件納入同一交易。
- [x] 實作 Worker 的事件領取、去重、摘要更新、重試及處理紀錄。
- [x] 兩個 React 專案加入 HTTP adapter，以 `VITE_OPERATIONS_API=true` 啟用，涵蓋登入還原、審核後重查和儀表板定期重新整理。本機設定見 [README.md](README.md)。

### 驗證與面試展示

- [x] 確認 API、Worker 和兩個 React 專案可建置，並產生可重跑的 migration SQL 腳本。
- [x] 執行既有前端測試，會員站 60 項及營運站 39 項均通過。
- [x] 以 Playwright 重跑既有桌面與手機展示流程，會員站 18 項、營運站 10 項均通過。行情斷線重連與固定展示模式使用行情測試資料驗證。
- [x] 以 Playwright 在 HTTP 模式用測試 API 回應驗證兩站登入返回原頁、重新整理還原及登出，並確認營運站送出審核後重新查詢儀表板。
- [x] 以 EF Core SQL Server provider 離線檢查活動與通知的會員範圍查詢、審核條件及 Outbox 領取 SQL 可產生。
- [x] 驗證兩站的 HTTPS 代理可取得帶 `Secure` 和 `HttpOnly` 的防偽 Cookie。實際 API 共 17 個案例通過。包含未登入讀取、登出及送審共 15 個請求回 `401 UNAUTHORIZED`，兩站登入缺少防偽 token 共 2 個請求回 `400 VALIDATION_ERROR`。
- [x] 在 `localhost` 的 `OperationsDemo` 套用初始 migration。使用者以 Windows 驗證在 SSMS 手動確認資料表與 migration 紀錄。
- [x] 在使用者以 Windows 身分啟動的本機 API 上，兩站 login 均能執行 SQL Server 帳號查詢。帶有效防偽 token 的不存在帳號回 `401 UNAUTHORIZED`，缺少 token 回 `400 VALIDATION_ERROR`。
- [x] 重跑 migration 並執行 seed 兩次，核對案件數與摘要，確認沒有重複建立資料。
- [x] 用 Playwright 在兩站 HTTPS 頁面實測真實 API 登入、返回原頁、重整還原與登出。以兩個會員帳號驗證跨帳號活動回 `404`，operator 送審回 `403`，reviewer 缺少防偽 token 的送審回 `400` 且案件仍待審。
- [x] 以真實 API 驗證會員可查本人錢包、活動明細、篩選分頁與通知，營運可搜尋客戶，並核對兩端同一筆活動的 ID 與金額。觀察到 2 位客戶、3 筆活動及 5 件審核案，實際待審與儀表板摘要皆為 2。
- [x] 驗證 API 錢包金額字串及幣別、空列表與相同排序值的分頁順序。
- [x] 用真實 SQL Server 整合測試讓兩位 reviewer 同時處理同案。確認一人成功、一人收到 `409`，資料庫只有一筆決策事件，重新登入仍可看到決策。
- [x] 模擬 API 在寫入 Outbox 時失敗，確認案件維持 pending、沒有殘留事件，重試可成功。
- [x] 暫停 Worker 後審核案件，確認案件立即更新、事件累積、摘要仍顯示舊數值與時間（時間欄位以 SQL 測試核對）。重啟 Worker 後確認摘要追上且待審數只減一。
- [x] 讓 Worker 寫入收據失敗，以新的 DbContext 恢復消費並重送同一事件 ID。核對摘要、處理紀錄和案件實際待審數，確認無漏算或重複扣減。
- [x] 在 Chromium 以真實 API 送審並追蹤儀表板更新。本機另實測幣安即時成交及 WebSocket 斷線重連。
- [x] 完成同一輪瀏覽器演練，涵蓋初始數值、暫停 Worker、兩人競爭、重啟、同 ID 重送及比對結果。

### 2026-12-15 整合驗收

- [瀏覽器腳本](scripts/browser-demo.mjs) 在臨時 Compose 專案啟動兩站 HTTPS、SQL Server、API 與 Worker。兩位 reviewer 同時核准 R-1001，回應為 200 與 409。member2 的通知頁出現一則核准通知。
- 暫停 Worker 期間儀表板為 7。重啟後為 6，重送事件 `E194CBD9-48A2-4CE0-AD41-89E216C4C833` 後仍為 6，與實際待審數一致。收據與通知各一筆，測試資料卷已清除。
- SQL Server 整合測試 10 項通過，包括舊版未處理事件升級、隔離、人工重送與通知範圍。會員站單元測試 64 項、Playwright 24 項，營運站單元測試 46 項、Playwright 14 項通過。
- 本機 Chromium 連線 BTCUSDT，exchangeInfo、ticker、klines 均回 200，收到即時成交。主動關閉 WebSocket 後重新建立連線，頁面恢復 live。此結果只代表本次測試網路。

### 2026-12-14 後端驗收紀錄

- Release 的 8 項 xUnit 整合測試在本機 SQL Server 通過。每個案例使用獨立資料庫。測試程式見 [OperationsTests.cs](tests/Operations.IntegrationTests/OperationsTests.cs)。
- Docker Compose 啟動 SQL Server 2022、init、API、Worker。readiness 回 Healthy，Swagger UI 和經代理的防偽請求皆回 200。
- 停止 Worker，兩位 reviewer 對 R-1001 同時送出 approve，分別收到 200 和 409。實際待審數為 1，儀表板仍為 2。啟動 Worker 後透過 API 讀回 1。事件 ID 為 61410488-1b6d-4051-96de-8f6d734941cf。測試資料卷已清理。
- 提交 `221df35` 的 [GitHub Actions 建置與整合測試](https://github.com/rainandcat/operations-backend/actions/runs/49322957973) 已通過。
