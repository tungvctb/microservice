import { ApiException } from '@/lib/api-client'

const unknownResult = 'Chưa rõ kết quả, xem lại trạng thái trước khi bấm lần nữa.'

// Hết giờ, mất mạng, cổng vào không chuyển được trả lời: lệnh có thể vẫn đã chạy.
function isUnknownResult(error: ApiException) {
  if (error.code === 'payment.refund_unconfirmed') return true
  return error.code === 'network.error' && (error.status === undefined || error.status >= 500)
}

/** Lỗi của lệnh đụng tới tiền: tiêu đề và câu để hiện, kèm cờ cho biết hộp đang mở đã cũ. */
export function describeActionError(error: unknown, declinedTitle = 'Hoàn tiền thất bại') {
  if (!(error instanceof ApiException)) return { title: 'Không thực hiện được', stale: false }
  if (isUnknownResult(error)) return { title: unknownResult, stale: true }
  return {
    title: error.code === 'payment.gateway_declined' ? declinedTitle : 'Không thực hiện được',
    message: error.message,
    // 404, 409: dữ liệu đang thấy không còn đúng.
    stale: error.status === 409 || error.status === 404,
  }
}
