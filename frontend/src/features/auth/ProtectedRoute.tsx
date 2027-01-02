import { Loader2 } from 'lucide-react'
import { Navigate, Outlet, useLocation } from 'react-router-dom'
import { useAuth } from './auth-context'

export function ProtectedRoute({ roles }: { roles?: string[] }) {
  const { isAuthenticated, hasRole, loading, signedOut } = useAuth()
  const location = useLocation()

  if (loading) {
    return (
      <div className="flex min-h-screen items-center justify-center">
        <Loader2 className="h-6 w-6 animate-spin text-brand-500" />
      </div>
    )
  }

  if (!isAuthenticated) {
    const to = signedOut
      ? '/login'
      : `/login?redirect=${encodeURIComponent(location.pathname + location.search)}`
    return <Navigate to={to} replace />
  }

  if (roles && !hasRole(...roles)) {
    return (
      <div className="flex min-h-[60vh] flex-col items-center justify-center gap-2 text-center">
        <p className="text-lg font-semibold text-slate-800">Không đủ quyền truy cập</p>
        <p className="text-sm text-slate-500">
          Trang này chỉ dành cho: {roles.join(', ')}.
        </p>
      </div>
    )
  }

  return <Outlet />
}
