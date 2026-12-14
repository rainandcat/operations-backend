# Operations API v1

開發環境提供 [Swagger UI](http://127.0.0.1:5080/swagger/index.html) 與 [OpenAPI JSON](http://127.0.0.1:5080/openapi/v1.json)。以下路徑以 `/api/v1` 為前綴。Swagger 可瀏覽路由與請求格式，登入操作請透過 HTTPS 代理。Swagger 不會自動取得防偽 token。

## 登入流程

將 `{area}` 替換成 client 或 manager。兩站使用不同的驗證 Cookie。瀏覽器應使用同源請求並保留 Cookie。

| 方法與路徑 | 輸入與效果 |
| --- | --- |
| GET /{area}/session/antiforgery | 取 data.token 和防偽 Cookie |
| POST /{area}/session | JSON 包含 login、password，成功後簽發 Secure、HttpOnly Cookie |
| GET /{area}/session | 還原會員 accountId、displayName 或員工 actorId、displayName、permissions |
| DELETE /{area}/session | 登出成功回 204 |

每次 POST、DELETE 前重新取得 token 並帶入 `X-CSRF-Token`，登入前的 token 不能當作登入後的 token。登入每個來源 IP 每分鐘最多 30 次。

## 業務端點

| 方法與路徑 | 權限 | 參數或回應 |
| --- | --- | --- |
| GET /client/wallet/overview | 會員本人 | accountId、displayName、totalBalance、currencyCode、updatedAt |
| GET /client/activities | 會員本人 | kind、sort、分頁 |
| GET /client/activities/{id} | 會員本人 | 活動明細 |
| GET /client/notifications | 會員本人 | kind 為 activity、account、system，可分頁 |
| GET /manager/dashboard | 員工 | summary 含客戶數、活動數、待審數與摘要時間，recentActivity 最多五筆 |
| GET /manager/customers | 員工 | search 最長 256 字元、status、sort、分頁 |
| GET /manager/customers/{id} | 員工 | 客戶明細 |
| GET /manager/activities | 員工 | kind、status、sort、分頁 |
| GET /manager/activities/{id} | 員工 | 活動明細含 customerId |
| GET /manager/reviews | reviewer | 案件列表，依送審時間倒序 |
| POST /manager/reviews/{id}/decision | reviewer | JSON `{"decision":"approve"}`，也支援 request_info、reject |

- 分頁使用 page（1 至 1000000）和 pageSize（1 至 100），預設 1、10。同值按 ID 升序。
- 活動 kind 可用 credit、debit、transfer，status 可用 pending、completed、declined，sort 可用 newest、oldest。
- 客戶 status 可用 active、restricted、pending_review，sort 可用 joined_oldest、name_asc。
- 決策只允許 pending 轉為 approved、needs_info、rejected。成功後重查案件，會員可立即透過 notifications?kind=account 讀到一則 Review decision。案件、通知和事件同時提交，摘要由 Worker 非同步更新。

## 回應範例

`GET /api/v1/client/activities?kind=debit&page=1&pageSize=5`

```json
{
  "data": [
    {
      "id": "A-1002",
      "kind": "debit",
      "status": "completed",
      "amount": "49.50",
      "currencyCode": "USD",
      "occurredAt": "2026-12-13T08:00:00+00:00"
    }
  ],
  "updatedAt": "2026-12-14T08:00:00+00:00",
  "page": 1,
  "pageSize": 5,
  "total": 1
}
```

一般成功回應含 data、updatedAt。分頁列表另含 page、pageSize、total。ID 和金額為字串，時間為 UTC。失敗範例為 `{"code":"CONFLICT"}`。

| HTTP | 代碼 | 客戶端處理 |
| --- | --- | --- |
| 400 | VALIDATION_ERROR | 檢查輸入與 token |
| 401 | UNAUTHORIZED | 重新登入 |
| 403 | FORBIDDEN | 檢查員工權限 |
| 404 | NOT_FOUND | 資料不存在或不屬於會員 |
| 409 | CONFLICT | 重查已處理案件 |
| 429 | UNAVAILABLE | 等待限流窗口結束 |
| 500 | UNAVAILABLE | 檢查後端日誌，寫入前先核對最新狀態 |

健康檢查不含 API 前綴。`GET /health/live` 確認程序能回應，`GET /health/ready` 查詢 SQL Server 的摘要基準。失敗時回 503。兩者皆不代表 Worker 已追上事件。
