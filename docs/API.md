# Tham chiếu API

Mọi endpoint đi qua gateway tại `http://localhost:5000`. Gọi thẳng service cũng được
(cổng 5100–5105) nhưng khi đó phải tự xử lý CORS.

## Định dạng phản hồi

Mọi endpoint (trừ `204 No Content`) trả về envelope thống nhất:

```json
{
  "success": true,
  "data": { },
  "error": null,
  "correlationId": "a1b2c3...",
  "timestamp": "2026-09-23T10:00:00Z"
}
```

Khi lỗi:

```json
{
  "success": false,
  "data": null,
  "error": {
    "code": "product.sku_duplicated",
    "message": "SKU 'LAP-001' đã tồn tại.",
    "details": null
  },
  "correlationId": "a1b2c3...",
  "timestamp": "2026-09-23T10:00:00Z"
}
```

| HTTP | Khi nào |
|---|---|
| 400 | Dữ liệu không hợp lệ (`details` liệt kê từng lỗi field) |
| 401 | Thiếu/hết hạn token |
| 403 | Không đủ quyền, hoặc truy cập tài nguyên của người khác |
| 404 | Không tìm thấy |
| 409 | Xung đột (SKU trùng, hết hàng, concurrency) |
| 429 | Vượt rate limit |
| 500 | Lỗi hệ thống |

Body hay query không đọc được (JSON hỏng, sai kiểu, thiếu trường bắt buộc) trả 400 với `code`
`validation.failed`, câu "Dữ liệu gửi lên không hợp lệ." và `details` là tên các trường sai (không có khi
không xác định được trường).

Trường enum trong body chỉ nhận đúng một tên (không phân biệt hoa thường); không nhận số hay chuỗi gộp.

## Xác thực

```
Authorization: Bearer <access_token>
```

Access token sống 60 phút. Hết hạn thì gọi `POST /api/auth/refresh` với refresh token
(frontend đã tự động hóa việc này).

---

## Identity — `/api/auth`, `/api/users`

| Method | Endpoint | Quyền | Mô tả |
|---|---|---|---|
| POST | `/api/auth/register` | — | Đăng ký (mặc định vai trò `Customer`) |
| POST | `/api/auth/login` | — | Đăng nhập, trả access + refresh token |
| POST | `/api/auth/refresh` | — | Xoay vòng token |
| POST | `/api/auth/logout` | Đăng nhập | Thu hồi mọi refresh token |
| GET | `/api/users/me` | Đăng nhập | Hồ sơ hiện tại |
| PUT | `/api/users/me` | Đăng nhập | Cập nhật họ tên, điện thoại |
| POST | `/api/users/me/change-password` | Đăng nhập | Đổi mật khẩu (thu hồi mọi phiên) |
| GET | `/api/users` | Admin | Danh sách, có `search`, `role`, `isActive`, phân trang |
| PUT | `/api/users/{id}/roles` | Admin | Gán vai trò |
| PATCH | `/api/users/{id}/status` | Admin | Khóa / mở khóa |

```bash
curl -X POST http://localhost:5000/api/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"admin@shop.local","password":"Admin@123"}'
```

---

## Product — `/api/products`, `/api/categories`

| Method | Endpoint | Quyền | Mô tả |
|---|---|---|---|
| GET | `/api/products` | — | Tìm kiếm. Query: `search`, `categoryId`, `isActive`, `minPrice`, `maxPrice`, `sortBy` (`createdAt`\|`name`\|`price`\|`sku`), `descending`, `page`, `pageSize` |
| GET | `/api/products/{id}` | — | Chi tiết (có cache Redis 10 phút) |
| POST | `/api/products` | Admin, Manager | Tạo mới — phát `product.created`, Inventory tự tạo bản ghi tồn kho |
| PUT | `/api/products/{id}` | Admin, Manager | Sửa tên/mô tả/danh mục/ảnh |
| PATCH | `/api/products/{id}/price` | Admin, Manager | Đổi giá — phát `product.price_changed` |
| PATCH | `/api/products/{id}/status` | Admin, Manager | Bật/tắt bán |
| DELETE | `/api/products/{id}` | Admin | Xóa — phát `product.deleted` |
| GET | `/api/categories` | — | Danh sách (`onlyActive=true` để lọc) |
| GET | `/api/categories/{id}` | — | Chi tiết |
| POST | `/api/categories` | Admin, Manager | Tạo |
| PUT | `/api/categories/{id}` | Admin, Manager | Sửa |
| DELETE | `/api/categories/{id}` | Admin | Xóa — **409** nếu còn sản phẩm bên trong |

```bash
curl -X POST http://localhost:5000/api/products \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{
    "sku": "TEST-001",
    "name": "Sản phẩm thử",
    "price": 250000,
    "currency": "VND",
    "categoryId": "<guid>",
    "initialStock": 50
  }'
```

---

## Inventory — `/api/stocks`, `/api/reservations`

| Method | Endpoint | Quyền | Mô tả |
|---|---|---|---|
| GET | `/api/stocks` | — | Query: `search`, `lowStockOnly`, `warehouseCode`, phân trang |
| GET | `/api/stocks/low-stock` | — | Mặt hàng dưới ngưỡng cảnh báo |
| GET | `/api/stocks/product/{productId}` | — | Tồn kho 1 sản phẩm |
| GET | `/api/stocks/product/{productId}/movements` | — | Nhật ký biến động |
| POST | `/api/stocks` | Admin, Manager | Tạo bản ghi tồn kho thủ công |
| POST | `/api/stocks/product/{productId}/receive` | Admin, Manager | Nhập kho |
| POST | `/api/stocks/product/{productId}/adjust` | Admin, Manager | Điều chỉnh sau kiểm kê |
| PATCH | `/api/stocks/product/{productId}/reorder-level` | Admin, Manager | Đặt ngưỡng cảnh báo |
| GET | `/api/reservations/order/{orderId}` | — | Xem giữ chỗ của 1 đơn |
| POST | `/api/reservations` | Đăng nhập | Giữ chỗ thủ công (luồng chính dùng gRPC) |
| POST | `/api/reservations/order/{orderId}/commit` | Admin, Manager | Chốt giữ chỗ |
| POST | `/api/reservations/order/{orderId}/release` | Admin, Manager | Nhả giữ chỗ |

> `quantityAvailable = quantityOnHand − quantityReserved`

---

## Order — `/api/orders`

Tất cả endpoint yêu cầu đăng nhập. Khách chỉ thấy đơn của mình; Admin/Manager thấy tất cả.

| Method | Endpoint | Quyền | Mô tả |
|---|---|---|---|
| GET | `/api/orders` | Đăng nhập | Query: `status`, `orderNumber`, `fromUtc`, `toUtc`, phân trang |
| GET | `/api/orders/statistics` | Đăng nhập | Số đơn theo trạng thái + doanh thu |
| GET | `/api/orders/{id}` | Chủ đơn / Staff | Chi tiết đầy đủ |
| POST | `/api/orders` | Đăng nhập | **Khởi động saga đặt hàng** |
| POST | `/api/orders/{id}/cancel` | Chủ đơn / Staff | Hủy — phát `order.cancelled`, kho tự nhả |
| POST | `/api/orders/{id}/ship` | Admin, Manager | Chuyển sang đang giao |
| POST | `/api/orders/{id}/complete` | Admin, Manager | Hoàn tất |

```bash
curl -X POST http://localhost:5000/api/orders \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{
    "lines": [ { "productId": "<guid>", "quantity": 2 } ],
    "shippingAddress": {
      "recipientName": "Nguyễn Văn A",
      "phone": "0901234567",
      "street": "12 Nguyễn Huệ",
      "ward": "Bến Nghé",
      "district": "Quận 1",
      "city": "Hồ Chí Minh"
    },
    "paymentMethod": "CreditCard"
  }'
```

**Lưu ý**: không gửi giá lên — server tự lấy giá từ catalog qua gRPC.

### Vòng đời trạng thái

```
Pending → AwaitingPayment → Confirmed → Shipped → Completed
                 │               │
                 └───────────────┴──────▶ Cancelled
```

---

## Payment — `/api/payments`

| Method | Endpoint | Quyền | Mô tả |
|---|---|---|---|
| GET | `/api/payments` | Đăng nhập | Query: `orderId`, `customerId`, `status`, `method`, `needsRefund`, phân trang. Khách chỉ nhận giao dịch của mình, `customerId` gửi lên bị bỏ qua |
| GET | `/api/payments/{id}` | Chủ giao dịch, Admin, Manager | Chi tiết + lịch sử hoàn tiền. Người khác: 403 `payment.forbidden` |
| GET | `/api/payments/order/{orderId}` | Chủ giao dịch, Admin, Manager | Giao dịch của 1 đơn. Người khác, hoặc đơn chưa có giao dịch: 403 `payment.forbidden` (Admin, Manager nhận 404) |
| POST | `/api/payments` | Admin, Manager | Tạo thủ công (luồng chính là tự động qua Kafka). Số tiền, loại tiền hoặc khách không khớp đơn thì đơn không được xác nhận |
| POST | `/api/payments/{id}/capture` | Admin, Manager | Thu tiền giao dịch đang `Authorized` (COD) |
| POST | `/api/payments/{id}/refund` | Admin, Manager | Hoàn tay (một phần hoặc toàn bộ). Body: `amount`, `reason`, `expectedRefundedAmount` (cho trống) |
| POST | `/api/payments/{id}/refunds/{refundId}/approve` | Admin, Manager | Duyệt khoản cần hoàn, cũng dùng để thử lại. Không có body |
| POST | `/api/payments/{id}/refunds/{refundId}/close-cod` | Admin, Manager | Đóng khoản của đơn COD. Body: `outcome` (`ReturnedToCustomer`, `NotCollected`), `note` (bắt buộc, tối đa 300) |
| POST | `/api/payments/{id}/fail` | Admin | Đánh dấu thất bại thủ công |

**Đơn đã hủy:** đơn đã thu tiền thì sinh một khoản cần hoàn; đơn COD chưa thu thì giao dịch thành `Cancelled`.
Thu tiền và tạo thanh toán cho đơn đã hủy đều bị từ chối.

**`PaymentDto`** thêm `orderNumber` (chỉ Admin, Manager; giao dịch không có mã thì null) và `canRefund`
(còn tiền hoàn được và không có khoản nào đang giữ tiền). `refundableAmount` đã trừ các khoản đang giữ tiền.
`needsRefund=true` lọc giao dịch còn ít nhất một khoản đang giữ tiền; số giao dịch ở `totalCount`.

**`RefundDto`** thêm `status`, `source`, `failureReason`, `note`, `approvedAtUtc`, `completedAtUtc`, `canApprove`,
`canCloseCod`. `failureReason`, `note` chỉ có giá trị với Admin, Manager; hai cờ luôn false với người khác.
Field null không có mặt trong JSON.

| `status` | Nghĩa | Giữ tiền |
|---|---|---|
| `Due` | Cần hoàn, chờ duyệt | có |
| `Processing` | Đang hoàn, hoặc chưa rõ kết quả (có `failureReason`) | có |
| `Declined` | Cổng từ chối | có, trừ khoản `source=Manual` |
| `Succeeded` | Đã hoàn | không |
| `NotCollected` | Đóng, chưa thu thật | không |

`source`: `OrderCancelled` (mỗi giao dịch tối đa một), `Manual` (hoàn tay), `ManualDue` (hoàn tay bị từ chối khi
đơn đã hủy). Khoản `Processing` thử lại được khi đã ghi chưa rõ kết quả, hoặc lần thử gần nhất quá 5 phút; thử lại
gửi cùng khóa chống trùng. Cổng được chờ tối đa 60 giây.

| Lỗi | HTTP | `code` |
|---|---|---|
| Không có khoản hoàn | 404 | `payment.refund_not_found` |
| Hoàn tay khi có khoản đang giữ tiền; "chưa thu" khi còn khoản `Processing` | 409 | `payment.refund_in_progress` |
| Khoản đang được hoàn | 409 | `payment.refund_processing` |
| Khoản đã xử lý xong | 409 | `payment.refund_closed` |
| Không xử lý theo cách đó được (COD và không COD) | 409 | `payment.refund_wrong_method` |
| "Chưa thu" khi đã hoàn một phần | 409 | `payment.refund_already_partial` |
| Cổng từ chối | 409 | `payment.gateway_declined` |
| Chưa rõ cổng đã hoàn chưa | 409 | `payment.refund_unconfirmed` |
| Thu tiền, tạo thanh toán cho đơn đã hủy | 409 | `payment.order_cancelled` |
| Hai người cùng bấm, hoặc `expectedRefundedAmount` đã cũ | 409 | `concurrency.conflict` |
| Ghi chú trống hoặc quá 300 ký tự | 400 | `validation.failed` |

**Cổng thanh toán giả lập**: đơn có tổng tiền chia hết cho 13 luôn bị từ chối
(`PaymentGateway__ForceFailAmountMultiple`), cộng thêm 10% lỗi ngẫu nhiên.

---

## Notification — `/api/notifications` + SignalR

| Method | Endpoint | Quyền | Mô tả |
|---|---|---|---|
| GET | `/api/notifications` | Đăng nhập | Thông báo của tôi, của vai trò mình và broadcast. Query: `isRead`, `severity`, phân trang |
| GET | `/api/notifications/unread-count` | Đăng nhập | Số chưa đọc |
| POST | `/api/notifications/{id}/read` | Đăng nhập | Đánh dấu đã đọc |
| POST | `/api/notifications/read-all` | Đăng nhập | Đánh dấu tất cả |
| DELETE | `/api/notifications/{id}` | Chủ sở hữu | Xóa |
| POST | `/api/notifications` | Admin, Manager | Gửi thủ công (`targetRole` tùy chọn, tối đa 50 ký tự) |

**Ai thấy một thông báo:** có `recipientId` thì chỉ người đó; không có mà có `targetRole` thì mọi người có vai trò đó;
không có cả hai thì mọi người. Luật này áp cho danh sách, số chưa đọc, đánh dấu đã đọc (sai vai trò trả 403
`notification.forbidden`) và `read-all`. Trạng thái đã đọc của thông báo theo vai trò dùng chung cho cả vai trò.
`read-all` không đụng thông báo gửi mọi người. Xóa chỉ áp cho thông báo gửi riêng.

`recipientId`, `targetRole` là null thì không có mặt trong JSON của API.

| Thông báo | Nhận | `link` |
|---|---|---|
| Có khoản cần hoàn tiền (`payment.refund_due`) | vai trò `Manager` | `/payments?needsRefund=true` |
| Đã hoàn tiền (`payment.refunded`) | khách của đơn | `/orders/{orderId}` |

`metadata` của hai thông báo này có `orderId`.

### SignalR Hub

```
ws://localhost:5000/hubs/notifications?access_token=<jwt>
```

| Sự kiện từ server | Payload |
|---|---|
| `ReceiveNotification` | Object `AppNotification` đầy đủ |
| `UnreadCountChanged` | `number` |

Con số của `UnreadCountChanged`, và số của gRPC `GetUnreadCount`, được tính khi không biết vai trò của người nhận
hoặc chỉ là ảnh chụp lúc gửi: client nên coi đó là tín hiệu để tải lại `/api/notifications/unread-count`.

| Method gọi lên server | Trả về |
|---|---|
| `Ping` | `"pong"` |

```typescript
const connection = new HubConnectionBuilder()
  .withUrl('/hubs/notifications', { accessTokenFactory: () => token })
  .withAutomaticReconnect()
  .build()

connection.on('ReceiveNotification', (n) => console.log(n.title))
await connection.start()
```

---

## gRPC

Không expose qua gateway — chỉ dùng nội bộ giữa các service. Reflection được bật ở môi trường
Development nên gọi thử được bằng `grpcurl`:

```bash
grpcurl -plaintext localhost:5101 list
grpcurl -plaintext -d '{"id":"<guid>"}' \
  localhost:5101 ecommerce.product.ProductGrpcService/GetProduct
```

| Service | Cổng | Method |
|---|---|---|
| ProductGrpcService | 5101 | `GetProduct`, `GetProductsByIds`, `ValidateProducts` |
| InventoryGrpcService | 5102 | `GetStock`, `GetStockBatch`, `ReserveStock`, `CommitReservation`, `ReleaseReservation` |
| OrderGrpcService | 5103 | `GetOrder`, `GetOrdersByCustomer` |
| PaymentGrpcService | 5104 | `AuthorizePayment`, `CapturePayment`, `RefundPayment`, `GetPaymentByOrder` |
| NotificationGrpcService | 5105 | `PushToUser`, `Broadcast`, `GetUnreadCount` |

> Số tiền trong proto truyền dạng **chuỗi** (`"129000.00"`) để tránh sai số dấu phẩy động.

---

## Health check

| Endpoint | Mục đích |
|---|---|
| `/health/live` | Tiến trình còn sống (dùng cho liveness probe) |
| `/health/ready` | Postgres + Redis + Kafka đều sẵn sàng (readiness probe) |
| `http://localhost:5000/health/services` | Gateway gom trạng thái toàn bộ service |
