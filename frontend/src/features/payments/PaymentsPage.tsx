import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useLocation, useSearchParams } from 'react-router-dom'
import { HandCoins, Undo2 } from 'lucide-react'
import { paymentApi } from './payment-api'
import { describeActionError } from './payment-errors'
import { ApproveRefundDialog, CloseCodDialog, ManualRefundDialog } from './PaymentDialogs'
import { RefundList } from './RefundList'
import { PageHeader } from '@/components/ui/PageHeader'
import { Button } from '@/components/ui/Button'
import { Badge, paymentStatusLabel, paymentStatusTone } from '@/components/ui/Badge'
import { Table, type Column } from '@/components/ui/Table'
import { Pagination } from '@/components/ui/Pagination'
import { ErrorState } from '@/components/ui/ErrorState'
import { useToast } from '@/components/ui/Toast'
import { formatDateTime, formatMoney } from '@/lib/format'
import type { CodOutcome, Payment, Refund } from '@/lib/types'

const statuses = ['Pending', 'Authorized', 'Captured', 'Failed', 'Refunded', 'PartiallyRefunded', 'Cancelled']

type Dialog =
  | { type: 'manual'; payment: Payment }
  | { type: 'approve'; payment: Payment; refund: Refund }
  | { type: 'cod'; payment: Payment; refund: Refund; outcome: CodOutcome }

export function PaymentsPage() {
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(20)
  const [dialog, setDialog] = useState<Dialog | null>(null)

  // Bộ lọc "Cần hoàn tiền" nằm trên địa chỉ, để đường dẫn trong thông báo mở đúng.
  const [params, setParams] = useSearchParams()
  const needsRefund = params.get('needsRefund') === 'true'
  const location = useLocation()
  const [locationKey, setLocationKey] = useState(location.key)
  // Mỗi lần đi tới địa chỉ đang lọc (bấm nút, bấm thông báo): về trang 1, bỏ lọc trạng thái.
  if (location.key !== locationKey) {
    setLocationKey(location.key)
    setPage(1)
    if (needsRefund) setStatus('')
  }

  const queryClient = useQueryClient()
  const toast = useToast()

  const query = {
    needsRefund: needsRefund || undefined,
    status: needsRefund ? undefined : status || undefined,
    page,
    pageSize,
  }

  const paymentsQuery = useQuery({
    queryKey: ['payments', query],
    queryFn: () => paymentApi.search(query),
    // Đổi bộ lọc thì không giữ dòng của bộ lọc cũ trong lúc tải.
    placeholderData: (previous, previousQuery) => {
      const last = previousQuery?.queryKey[1] as typeof query | undefined
      return last?.needsRefund === query.needsRefund && last?.status === query.status ? previous : undefined
    },
    refetchInterval: 20_000,
  })

  // Số giao dịch còn khoản phải xử lý, không theo bộ lọc trạng thái.
  const needsRefundCount = useQuery({
    queryKey: ['payments', 'needs-refund-count'],
    queryFn: () => paymentApi.search({ needsRefund: true, pageSize: 1 }),
    refetchInterval: 20_000,
  }).data?.totalCount

  // Xử lý xong dòng cuối của trang cuối thì lùi lại, không để bảng trống giả.
  const totalPages = paymentsQuery.isPlaceholderData ? undefined : paymentsQuery.data?.totalPages
  if (totalPages !== undefined && page > Math.max(totalPages, 1)) setPage(Math.max(totalPages, 1))

  const invalidate = () => queryClient.invalidateQueries({ queryKey: ['payments'] })

  const capture = useMutation({
    networkMode: 'always',
    mutationFn: paymentApi.capture,
    onSuccess: () => toast.success('Đã thu tiền giao dịch'),
    onError: (e) => {
      const { title, message } = describeActionError(e, 'Thu tiền thất bại')
      toast.error(title, message)
    },
    onSettled: invalidate,
  })

  // Hộp đã đóng hay đã mở hộp khác thì kết quả về muộn không đóng nhầm.
  const closeDialog = (opened: Dialog) => () => setDialog((current) => (current === opened ? null : current))

  const columns: Column<Payment>[] = [
    {
      key: 'transaction',
      header: 'Giao dịch',
      render: (row) => (
        <div>
          <p className="font-mono text-xs font-medium text-slate-900">
            {row.transactionRef ?? row.id.slice(0, 8)}
          </p>
          <p className="text-xs text-slate-400">
            Đơn: {row.orderNumber ?? `${row.orderId.slice(0, 8)}…`}
          </p>
        </div>
      ),
    },
    {
      key: 'amount',
      header: 'Số tiền',
      align: 'right',
      render: (row) => (
        <div>
          <p className="font-medium">{formatMoney(row.amount, row.currency)}</p>
          {row.refundedAmount > 0 && (
            <p className="text-xs text-violet-600">
              Đã hoàn {formatMoney(row.refundedAmount, row.currency)}
            </p>
          )}
        </div>
      ),
    },
    { key: 'method', header: 'Phương thức', render: (row) => <span className="text-slate-600">{row.method}</span> },
    {
      key: 'status',
      header: 'Trạng thái',
      align: 'center',
      render: (row) => (
        <div>
          <Badge tone={paymentStatusTone[row.status] ?? 'gray'}>
            {paymentStatusLabel[row.status] ?? row.status}
          </Badge>
          {row.failureReason && (
            <p className="mt-1 max-w-[16rem] truncate text-xs text-rose-500" title={row.failureReason}>
              {row.failureReason}
            </p>
          )}
        </div>
      ),
    },
    {
      key: 'refunds',
      header: 'Khoản hoàn',
      render: (row) => (
        <RefundList
          payment={row}
          onApprove={(refund) => setDialog({ type: 'approve', payment: row, refund })}
          onCloseCod={(refund, outcome) => setDialog({ type: 'cod', payment: row, refund, outcome })}
        />
      ),
    },
    {
      key: 'created',
      header: 'Thời điểm',
      render: (row) => <span className="text-slate-500">{formatDateTime(row.createdAtUtc)}</span>,
    },
    {
      key: 'actions',
      header: '',
      align: 'right',
      render: (row) => (
        <div className="flex justify-end gap-1">
          {row.status === 'Authorized' && (
            <button
              onClick={() => capture.mutate(row.id)}
              // Đang gửi thì khóa, để bấm đúp không ra hai kết quả trái nhau.
              disabled={capture.isPending}
              title="Thu tiền"
              className="rounded p-1.5 text-slate-400 hover:bg-slate-100 hover:text-emerald-600 disabled:cursor-not-allowed disabled:opacity-50"
            >
              <HandCoins className="h-4 w-4" />
            </button>
          )}

          {row.canRefund && (
            <button
              onClick={() => setDialog({ type: 'manual', payment: row })}
              title="Hoàn tiền"
              className="rounded p-1.5 text-slate-400 hover:bg-slate-100 hover:text-violet-600"
            >
              <Undo2 className="h-4 w-4" />
            </button>
          )}
        </div>
      ),
    },
  ]

  return (
    <>
      <PageHeader
        title="Thanh toán"
        description="Giao dịch được tạo tự động khi payment-service nhận sự kiện OrderPlaced từ Kafka."
      />

      <div className="card">
        <div className="flex flex-wrap gap-3 border-b border-slate-200 p-4">
          <select
            className="input w-auto"
            value={needsRefund ? '' : status}
            onChange={(e) => {
              setStatus(e.target.value)
              setPage(1)
              // Chọn một trạng thái thì nút "Cần hoàn tiền" tắt.
              if (needsRefund && e.target.value) setParams({})
            }}
          >
            <option value="">Mọi trạng thái</option>
            {statuses.map((s) => (
              <option key={s} value={s}>{paymentStatusLabel[s]}</option>
            ))}
          </select>

          <Button
            variant={needsRefund ? 'primary' : 'outline'}
            aria-pressed={needsRefund}
            onClick={() => {
              setStatus('')
              setParams(needsRefund ? {} : { needsRefund: 'true' })
            }}
          >
            Cần hoàn tiền{needsRefundCount === undefined ? '' : ` (${needsRefundCount})`}
          </Button>
        </div>

        {paymentsQuery.isError ? (
          <ErrorState error={paymentsQuery.error} onRetry={() => paymentsQuery.refetch()} />
        ) : (
          <>
            <Table
              columns={columns}
              rows={paymentsQuery.data?.items ?? []}
              rowKey={(row) => row.id}
              loading={paymentsQuery.isPending}
              emptyMessage="Chưa có giao dịch thanh toán nào."
            />

            {paymentsQuery.data && (
              <Pagination
                page={paymentsQuery.data.page}
                pageSize={paymentsQuery.data.pageSize}
                totalCount={paymentsQuery.data.totalCount}
                totalPages={paymentsQuery.data.totalPages}
                onPageChange={setPage}
                onPageSizeChange={(size) => { setPageSize(size); setPage(1) }}
              />
            )}
          </>
        )}
      </div>

      {dialog?.type === 'manual' && (
        <ManualRefundDialog payment={dialog.payment} onClose={closeDialog(dialog)} />
      )}
      {dialog?.type === 'approve' && (
        <ApproveRefundDialog payment={dialog.payment} refund={dialog.refund} onClose={closeDialog(dialog)} />
      )}
      {dialog?.type === 'cod' && (
        <CloseCodDialog
          payment={dialog.payment}
          refund={dialog.refund}
          outcome={dialog.outcome}
          onClose={closeDialog(dialog)}
        />
      )}
    </>
  )
}
