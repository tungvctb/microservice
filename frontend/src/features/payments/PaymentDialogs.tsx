import { useState, type FormEvent } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useForm } from 'react-hook-form'
import { paymentApi } from './payment-api'
import { describeActionError } from './payment-errors'
import { Modal } from '@/components/ui/Modal'
import { Button } from '@/components/ui/Button'
import { Input, Textarea } from '@/components/ui/Field'
import { useToast } from '@/components/ui/Toast'
import { formatMoney } from '@/lib/format'
import { ApiException } from '@/lib/api-client'
import type { CodOutcome, Payment, Refund } from '@/lib/types'

// Mỗi hộp giữ lệnh của riêng nó: đóng hộp giữa chừng thì kết quả vẫn được báo và bảng vẫn tải lại.
// `networkMode: 'always'`: mất mạng thì báo ngay, không giữ lệnh lại để tự gửi khi có mạng.

/** Hoàn tay. `payment` là bản chụp lúc mở hộp, kể cả số đã hoàn gửi kèm. */
export function ManualRefundDialog({ payment, onClose }: { payment: Payment; onClose: () => void }) {
  const toast = useToast()
  const queryClient = useQueryClient()
  const form = useForm<{ amount: number; reason: string }>({
    defaultValues: { amount: payment.refundableAmount, reason: '' },
  })

  const refund = useMutation({
    networkMode: 'always',
    mutationFn: (values: { amount: number; reason: string }) =>
      paymentApi.refund(payment.id, Number(values.amount), values.reason, payment.refundedAmount),
    onSuccess: () => {
      toast.success('Đã hoàn tiền')
      onClose()
    },
    onError: (e) => {
      const { title, message, stale } = describeActionError(e)
      toast.error(title, message)
      if (stale) onClose()
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['payments'] }),
  })

  const submit = form.handleSubmit((values) => {
    if (!refund.isPending) refund.mutate(values)
  })

  return (
    <Modal
      open
      title="Hoàn tiền giao dịch"
      description={`Tối đa có thể hoàn: ${formatMoney(payment.refundableAmount, payment.currency)}`}
      onClose={onClose}
      size="sm"
      footer={
        <>
          <Button variant="outline" onClick={onClose}>Hủy</Button>
          <Button onClick={submit} loading={refund.isPending}>Hoàn tiền</Button>
        </>
      }
    >
      <form className="space-y-4" onSubmit={submit}>
        <Input
          label="Số tiền hoàn"
          type="number"
          min={1}
          max={payment.refundableAmount}
          {...form.register('amount', { required: true, min: 1 })}
        />
        <Input
          label="Lý do"
          placeholder="Khách trả hàng, giao sai sản phẩm..."
          maxLength={300}
          {...form.register('reason', { validate: (value) => value.trim() !== '' })}
        />
      </form>
    </Modal>
  )
}

/** Hỏi lại trước khi duyệt hoặc thử lại. Không có ô sửa số tiền. */
export function ApproveRefundDialog(
  { payment, refund, onClose }: { payment: Payment; refund: Refund; onClose: () => void },
) {
  const toast = useToast()
  const queryClient = useQueryClient()

  const approve = useMutation({
    networkMode: 'always',
    mutationFn: () => paymentApi.approveRefund(payment.id, refund.id),
    onSuccess: () => toast.success('Đã hoàn tiền'),
    onError: (e) => {
      const { title, message } = describeActionError(e)
      toast.error(title, message)
    },
    onSettled: () => {
      onClose()
      return queryClient.invalidateQueries({ queryKey: ['payments'] })
    },
  })

  const orderNumber = payment.orderNumber ?? payment.orderId.slice(0, 8)

  return (
    <Modal
      open
      title={refund.status === 'Due' ? 'Duyệt hoàn tiền' : 'Thử lại'}
      onClose={onClose}
      size="sm"
      footer={
        <>
          <Button variant="outline" onClick={onClose}>Hủy</Button>
          <Button onClick={() => approve.mutate()} loading={approve.isPending}>Đồng ý</Button>
        </>
      }
    >
      <p className="text-sm text-slate-700">
        Hoàn {formatMoney(refund.amount, refund.currency)} cho đơn {orderNumber}?
      </p>
    </Modal>
  )
}

const codActions: Record<CodOutcome, { title: string; done: string }> = {
  ReturnedToCustomer: { title: 'Đã trả khách', done: 'Đã ghi nhận trả khách' },
  NotCollected: { title: 'Chưa thu thật', done: 'Đã đóng khoản, chưa thu' },
}

interface CodProps {
  payment: Payment
  refund: Refund
  outcome: CodOutcome
  onClose: () => void
}

/** Đóng khoản COD: ghi chú bắt buộc, không gọi cổng. */
export function CloseCodDialog({ payment, refund, outcome, onClose }: CodProps) {
  const toast = useToast()
  const queryClient = useQueryClient()
  const [note, setNote] = useState('')
  const [error, setError] = useState<string>()

  const close = useMutation({
    networkMode: 'always',
    mutationFn: (trimmed: string) => paymentApi.closeCod(payment.id, refund.id, outcome, trimmed),
    onSuccess: () => {
      toast.success(codActions[outcome].done)
      onClose()
    },
    onError: (e) => {
      // Lỗi của ghi chú hiện tại ô.
      if (e instanceof ApiException && e.code === 'validation.failed') return setError(e.message)
      const { title, message } = describeActionError(e)
      toast.error(title, message)
      onClose()
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['payments'] }),
  })

  const submit = (event?: FormEvent) => {
    event?.preventDefault()
    const trimmed = note.trim()
    const invalid = !trimmed ? 'Nhập ghi chú' : trimmed.length > 300 ? 'Tối đa 300 ký tự' : undefined
    setError(invalid)
    if (!invalid && !close.isPending) close.mutate(trimmed)
  }

  return (
    <Modal
      open
      title={codActions[outcome].title}
      description={formatMoney(refund.amount, refund.currency)}
      onClose={onClose}
      size="sm"
      footer={
        <>
          <Button variant="outline" onClick={onClose}>Hủy</Button>
          <Button onClick={() => submit()} loading={close.isPending}>Lưu</Button>
        </>
      }
    >
      <form onSubmit={submit}>
        <Textarea label="Ghi chú" rows={3} value={note} error={error} onChange={(e) => setNote(e.target.value)} />
      </form>
    </Modal>
  )
}
