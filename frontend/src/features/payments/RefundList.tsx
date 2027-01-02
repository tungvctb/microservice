import { Button } from '@/components/ui/Button'
import { Badge, refundStatusLabel, refundStatusTone } from '@/components/ui/Badge'
import { formatMoney } from '@/lib/format'
import type { CodOutcome, Payment, Refund } from '@/lib/types'

interface Props {
  payment: Payment
  onApprove: (refund: Refund) => void
  onCloseCod: (refund: Refund, outcome: CodOutcome) => void
}

/** Mọi khoản hoàn của một giao dịch, kể cả khoản đã xong, mỗi khoản một bộ nút. */
export function RefundList({ payment, onApprove, onCloseCod }: Props) {
  if (payment.refunds.length === 0) return null

  return (
    <ul className="min-w-[16rem] space-y-2">
      {payment.refunds.map((refund) => {
        // Đang hoàn mà đã có lý do nghĩa là cổng chưa cho biết kết quả.
        const status = refund.status === 'Processing' && refund.failureReason ? 'Unconfirmed' : refund.status

        return (
          <li key={refund.id} className="space-y-1">
            <div className="flex items-center gap-2">
              <span className="whitespace-nowrap font-medium">{formatMoney(refund.amount, refund.currency)}</span>
              <Badge tone={refundStatusTone[status] ?? 'gray'}>{refundStatusLabel[status] ?? status}</Badge>
            </div>
            {refund.failureReason && <p className="break-words text-xs text-rose-600">{refund.failureReason}</p>}
            {refund.note && <p className="break-words text-xs text-slate-500">{refund.note}</p>}

            {(refund.canApprove || refund.canCloseCod) && (
              <div className="flex flex-wrap gap-1">
                {refund.canApprove && (
                  <Button size="sm" variant="outline" onClick={() => onApprove(refund)}>
                    {refund.status === 'Due' ? 'Duyệt hoàn tiền' : 'Thử lại'}
                  </Button>
                )}
                {refund.canCloseCod && (
                  <>
                    <Button size="sm" variant="outline" onClick={() => onCloseCod(refund, 'ReturnedToCustomer')}>
                      Đã trả khách
                    </Button>
                    <Button size="sm" variant="outline" onClick={() => onCloseCod(refund, 'NotCollected')}>
                      Chưa thu thật
                    </Button>
                  </>
                )}
              </div>
            )}
          </li>
        )
      })}
    </ul>
  )
}
