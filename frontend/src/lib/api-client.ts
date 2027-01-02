import axios, {
  AxiosError,
  type AxiosInstance,
  type AxiosRequestConfig,
  type InternalAxiosRequestConfig,
} from 'axios'
import type { ApiResponse, AuthResult } from './types'

const BASE_URL = import.meta.env.VITE_API_BASE_URL ?? '/api'

const ACCESS_TOKEN_KEY = 'ecom.accessToken'
const REFRESH_TOKEN_KEY = 'ecom.refreshToken'

export const tokenStore = {
  get access() {
    return localStorage.getItem(ACCESS_TOKEN_KEY)
  },
  get refresh() {
    return localStorage.getItem(REFRESH_TOKEN_KEY)
  },
  save(auth: Pick<AuthResult, 'accessToken' | 'refreshToken'>) {
    localStorage.setItem(ACCESS_TOKEN_KEY, auth.accessToken)
    localStorage.setItem(REFRESH_TOKEN_KEY, auth.refreshToken)
  },
  clear() {
    localStorage.removeItem(ACCESS_TOKEN_KEY)
    localStorage.removeItem(REFRESH_TOKEN_KEY)
  },
}

/** Lỗi nghiệp vụ đã bóc khỏi envelope — UI chỉ cần đọc message/code. */
export class ApiException extends Error {
  constructor(
    public readonly code: string,
    message: string,
    public readonly details?: string[],
    public readonly status?: number,
  ) {
    super(message)
    this.name = 'ApiException'
  }
}

export const http: AxiosInstance = axios.create({
  baseURL: BASE_URL,
  timeout: 20_000,
  headers: { 'Content-Type': 'application/json' },
})

// --- Phiên trong tab này ------------------------------------------------
// Số đếm tăng mỗi lần kết thúc phiên. Yêu cầu nào bắt đầu ở phiên trước thì bỏ kết quả,
// để việc làm dở của người trước không đụng tới người đăng nhập sau.
type SessionConfig = AxiosRequestConfig & { _session?: number; _retried?: boolean; _refreshUsed?: string | null }

let sessionId = 0
let refreshPromise: Promise<string> | null = null
let loggingOut = false

export const apiSession = {
  get current() {
    return sessionId
  },
  /** Người dùng tự đăng xuất: từ đây đến hết phiên không tự chuyển trang kèm redirect. */
  beginLogout() {
    loggingOut = true
  },
  /** Bỏ kết quả của mọi việc đang chờ; token trong máy giữ nguyên. */
  abandonPending() {
    sessionId += 1
    loggingOut = false
    refreshPromise = null
  },
  /** Kết thúc phiên phía client: bỏ token và mọi việc đang chờ của phiên cũ. */
  end() {
    this.abandonPending()
    tokenStore.clear()
  },
}

const staleSession = () => new ApiException('auth.session_changed', 'Phiên đăng nhập đã thay đổi.')

// Đăng nhập, đăng ký là yêu cầu mở phiên mới: không xét số đếm, 401 là sai thông tin.
const opensSession = (url?: string) => url === '/auth/login' || url === '/auth/register'

// Refresh token trong máy đã khác cái đã dùng thì tab khác vừa đổi phiên: không đụng vào.
const sameRefreshToken = (used: string | null | undefined) => tokenStore.refresh === used

http.interceptors.request.use((config: InternalAxiosRequestConfig & SessionConfig) => {
  // Yêu cầu gửi lại giữ số ban đầu; phiên đã đổi thì không gửi nữa.
  config._session ??= sessionId
  if (!opensSession(config.url) && config._session !== sessionId) throw staleSession()

  const token = tokenStore.access
  if (token) config.headers.Authorization = `Bearer ${token}`
  return config
})

// --- Tự làm mới access token khi gặp 401 ---------------------------------
// Nhiều request 401 cùng lúc chỉ kích hoạt ĐÚNG MỘT lần gọi /auth/refresh;
// các request còn lại xếp hàng chờ token mới rồi phát lại.
const onUnauthorized = () => {
  if (loggingOut) return // logout() đang chạy, sẽ tự kết thúc phiên và về /login trơn
  tokenStore.clear()
  if (!location.pathname.startsWith('/login')) {
    location.href = `/login?redirect=${encodeURIComponent(location.pathname + location.search)}`
  }
}

async function refreshAccessToken(): Promise<string> {
  const session = sessionId
  const refreshToken = tokenStore.refresh

  try {
    if (!refreshToken) throw new ApiException('auth.no_refresh_token', 'Phiên đăng nhập đã hết hạn.')

    const { data } = await axios.post<ApiResponse<AuthResult>>(
      `${BASE_URL}/auth/refresh`,
      { refreshToken },
      { headers: { 'Content-Type': 'application/json' } },
    )

    if (!data.success || !data.data) {
      throw new ApiException(data.error?.code ?? 'auth.refresh_failed', 'Không làm mới được phiên.')
    }

    if (!sameRefreshToken(refreshToken)) throw staleSession()

    // Máy còn đúng token đã gửi thì vẫn lưu token mới: máy chủ đã bỏ token cũ.
    tokenStore.save(data.data)
    if (session !== sessionId) throw staleSession()
    return data.data.accessToken
  } catch (error) {
    // Máy không còn refresh token thì không có gì để giữ lại: vẫn đưa về trang đăng nhập.
    const ownsTokens = !tokenStore.refresh || sameRefreshToken(refreshToken)
    if (session === sessionId && ownsTokens) onUnauthorized()
    throw error
  }
}

function toApiException(error: AxiosError<ApiResponse<unknown>>) {
  const payload = error.response?.data
  return new ApiException(
    payload?.error?.code ?? 'network.error',
    payload?.error?.message ?? error.message ?? 'Không kết nối được máy chủ.',
    payload?.error?.details,
    error.response?.status,
  )
}

http.interceptors.response.use(
  (response) => {
    const config = response.config as SessionConfig
    if (!opensSession(config.url) && config._session !== sessionId) throw staleSession()
    return response
  },
  async (error: AxiosError<ApiResponse<unknown>>) => {
    // Lỗi ném từ interceptor gửi đi (phiên đã đổi) thì giữ nguyên.
    if (error instanceof ApiException) throw error

    const original = error.config as SessionConfig | undefined
    const status = error.response?.status

    if (!original || opensSession(original.url)) throw toApiException(error)
    if (original._session !== sessionId) throw staleSession()

    if (status === 401 && !original._retried && tokenStore.refresh) {
      original._retried = true
      const pending = (refreshPromise ??= (() => {
        const promise: Promise<string> = refreshAccessToken().finally(() => {
          if (refreshPromise === promise) refreshPromise = null
        })
        return promise
      })())

      // Làm mới lỗi thì refreshAccessToken đã tự quyết có đăng xuất hay không.
      const token = await pending.catch(() => {
        throw original._session === sessionId ? toApiException(error) : staleSession()
      })

      original._refreshUsed = tokenStore.refresh
      original.headers = { ...original.headers, Authorization: `Bearer ${token}` }
      return http.request(original)
    }

    const replacedElsewhere = original._retried && !!tokenStore.refresh && !sameRefreshToken(original._refreshUsed)
    if (status === 401 && !replacedElsewhere) onUnauthorized()

    throw toApiException(error)
  },
)

/** Bóc envelope ApiResponse, ném ApiException nếu service báo lỗi. */
async function unwrap<T>(promise: Promise<{ data: ApiResponse<T> }>): Promise<T> {
  const { data } = await promise
  if (!data.success) {
    throw new ApiException(
      data.error?.code ?? 'unknown',
      data.error?.message ?? 'Yêu cầu thất bại.',
      data.error?.details,
    )
  }
  return data.data as T
}

export const api = {
  get: <T>(url: string, config?: AxiosRequestConfig) => unwrap<T>(http.get(url, config)),
  post: <T>(url: string, body?: unknown, config?: AxiosRequestConfig) =>
    unwrap<T>(http.post(url, body, config)),
  put: <T>(url: string, body?: unknown) => unwrap<T>(http.put(url, body)),
  patch: <T>(url: string, body?: unknown) => unwrap<T>(http.patch(url, body)),
  /** DELETE trả 204 không có body — không bóc envelope. */
  delete: async (url: string): Promise<void> => {
    await http.delete(url)
  },
}
