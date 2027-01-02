import {
  createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode,
} from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api, apiSession, tokenStore } from '@/lib/api-client'
import type { AuthResult, User } from '@/lib/types'

interface AuthState {
  user: User | null
  loading: boolean
  /** Người dùng vừa bấm đăng xuất: về /login trơn, không đưa người sau vào trang của người trước. */
  signedOut: boolean
  isAuthenticated: boolean
  hasRole: (...roles: string[]) => boolean
  login: (email: string, password: string) => Promise<void>
  register: (input: RegisterInput) => Promise<void>
  logout: () => Promise<void>
  /** Rời trang đăng nhập, đăng ký: kết quả đang chờ không được mở phiên nữa. */
  abandonSignIn: () => void
  refreshProfile: () => Promise<void>
}

export interface RegisterInput {
  email: string
  password: string
  fullName: string
  phone?: string
}

const AuthContext = createContext<AuthState | null>(null)

export function AuthProvider({ children }: { children: ReactNode }) {
  const [user, setUser] = useState<User | null>(null)
  const [loading, setLoading] = useState(true)
  const [signedOut, setSignedOut] = useState(false)
  const queryClient = useQueryClient()

  // Mọi đường đổi phiên đi qua đây. Thứ tự: số đếm, token, người dùng, truy vấn, cache.
  const endSession = useCallback(() => {
    apiSession.end()
    setUser(null)
    setSignedOut(false)
    void queryClient.cancelQueries()
    queryClient.clear() // cả cache truy vấn lẫn cache lệnh
  }, [queryClient])

  // Chỉ lần đăng nhập, đăng ký mới nhất mà người dùng còn đang chờ mới được mở phiên.
  const signInAttempt = useRef(0)
  const abandonSignIn = useCallback(() => {
    signInAttempt.current += 1
  }, [])

  const startSession = useCallback(async (url: string, body: unknown) => {
    const attempt = ++signInAttempt.current
    // Người dùng đã chọn đăng nhập: bỏ lần khôi phục phiên đang chờ, dù nó thành công hay lỗi,
    // không thì nó đưa vào app bằng tài khoản cũ và hủy lần đăng nhập này.
    apiSession.abandonPending()
    setLoading(false)
    const result = await api.post<AuthResult>(url, body)
    // Ném lỗi để trang đã rời đi không tự chuyển hướng tiếp.
    if (attempt !== signInAttempt.current) throw new Error('Lần đăng nhập này đã bị bỏ.')
    endSession()
    tokenStore.save(result)
    setUser(result.user)
    // Không chờ /users/me của phiên trước.
    setLoading(false)
  }, [endSession])

  const refreshProfile = useCallback(async () => {
    if (!tokenStore.access) {
      setUser(null)
      return
    }
    const session = apiSession.current
    try {
      const profile = await api.get<User>('/users/me')
      if (session === apiSession.current) setUser(profile)
    } catch {
      // Token hỏng/hết hạn: xóa sạch để buộc đăng nhập lại.
      if (session === apiSession.current) endSession()
    }
  }, [endSession])

  // Khôi phục phiên khi mở lại tab.
  useEffect(() => {
    void refreshProfile().finally(() => setLoading(false))
  }, [refreshProfile])

  const login = useCallback(async (email: string, password: string) => {
    await startSession('/auth/login', { email, password })
  }, [startSession])

  const register = useCallback(async (input: RegisterInput) => {
    await startSession('/auth/register', input)
  }, [startSession])

  const logout = useCallback(async () => {
    const session = apiSession.current
    apiSession.beginLogout()
    try {
      // Gọi trước khi kết thúc phiên vì yêu cầu này cần token.
      await api.post('/auth/logout')
    } catch {
      // Server không phản hồi cũng phải đăng xuất được ở phía client.
    }
    // Phiên đã đổi trong lúc chờ (bấm hai lần) thì không đụng tới phiên mới.
    if (session !== apiSession.current) return
    endSession()
    setSignedOut(true)
  }, [endSession])

  const value = useMemo<AuthState>(
    () => ({
      user,
      loading,
      signedOut,
      isAuthenticated: user !== null,
      hasRole: (...roles) => roles.some((role) => user?.roles.includes(role) ?? false),
      login,
      register,
      logout,
      abandonSignIn,
      refreshProfile,
    }),
    [user, loading, signedOut, login, register, logout, abandonSignIn, refreshProfile],
  )

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>
}

export function useAuth(): AuthState {
  const context = useContext(AuthContext)
  if (!context) throw new Error('useAuth phải nằm trong <AuthProvider>.')
  return context
}
