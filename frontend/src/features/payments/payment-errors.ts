import { ApiException } from '@/lib/api-client'

const unknownResult = 'Chưa rõ kết quả, xem lại trạng thái trước khi bấm lần nữa.'

// Lệnh đã được xử lý rồi (kể cả do trình duyệt tự gửi lại): không được ghi là không làm được.
const alreadyHandled = ['concurrency.conflict', 'payment.refund_closed', 'payment.refund_processing']

type ActionError = { title: string; message?: string; stale: boolean }

// Hết giờ, mất mạng, cổng vào không chuyển được trả lời: lệnh có thể vẫn đã chạy.
function isUnknownResult(error: ApiException) {
  if (error.code === 'payment.refund_unconfirmed') return true
  return error.code === 'network.error' && (error.status === undefined || error.status >= 500)
}

/** Hoàn tay, duyệt hoặc thử lại, đóng COD: máy chủ có thể lỗi sau khi cổng đã hoàn, nên 5xx nào cũng là chưa rõ. */
export function describeRefundError(error: unknown): ActionError {
  if (error instanceof ApiException && (error.status ?? 0) >= 500) return { title: unknownResult, stale: true }
  return describeActionError(error)
}

/** Lỗi của lệnh đụng tới tiền: tiêu đề và câu để hiện, kèm cờ cho biết hộp đang mở đã cũ. */
export function describeActionError(error: unknown, declinedTitle = 'Hoàn tiền thất bại'): ActionError {
  if (!(error instanceof ApiException)) return { title: 'Không thực hiện được', stale: false }
  if (isUnknownResult(error)) return { title: unknownResult, stale: true }
  if (alreadyHandled.includes(error.code)) return { title: error.message, stale: true }
  return {
    title: error.code === 'payment.gateway_declined' ? declinedTitle : 'Không thực hiện được',
    message: error.message,
    // 404, 409: dữ liệu đang thấy không còn đúng.
    stale: error.status === 409 || error.status === 404,
  }
}
