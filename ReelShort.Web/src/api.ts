// Khớp với cổng Development hiện có trong ReelShort.API/Properties/launchSettings.json.
import type { Credentials, CurrentUser, RegisterCredentials, User } from './types';
import {
  clearStoredSession,
  getSessionEpoch,
  mergeUserProfileIntoSession,
  notifySessionExpired,
  notifySessionUpdated,
  readStoredSession,
  writeStoredSession,
} from './features/auth/session';

const API_URL = import.meta.env.VITE_API_URL || 'http://localhost:5234/api';
const LOGOUT_TIMEOUT_MS = 5000;

interface ApiEnvelope<T> {
  data?: T;
  message?: string;
  errors?: string[];
}

export class SessionExpiredError extends Error {
  constructor(message = 'Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.') {
    super(message);
    this.name = 'SessionExpiredError';
  }
}

let inFlightRefresh: { epoch: number; promise: Promise<User> } | null = null;

function buildAuthHeaders(accessToken: string, headers?: HeadersInit): Headers {
  const merged = new Headers(headers);
  merged.set('Authorization', `Bearer ${accessToken}`);
  return merged;
}

function buildApiUrl(path: string): string {
  if (path.startsWith('http://') || path.startsWith('https://')) {
    return path;
  }
  return `${API_URL}${path.startsWith('/') ? path : `/${path}`}`;
}

export async function login(credentials: Credentials, signal?: AbortSignal): Promise<User> {
  const response = await fetch(`${API_URL}/auth/login`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(credentials),
    signal,
  });
  const payload: ApiEnvelope<User> = await response.json().catch(() => ({}));
  if (!response.ok)
    throw new Error(payload.message || payload.errors?.[0] || 'Đăng nhập không thành công.');
  return payload.data || (payload as User);
}

export async function register(
  credentials: RegisterCredentials,
  signal?: AbortSignal,
): Promise<User> {
  const response = await fetch(`${API_URL}/auth/register`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(credentials),
    signal,
  });
  const payload: ApiEnvelope<User> = await response.json().catch(() => ({}));
  if (!response.ok)
    throw new Error(payload.message || payload.errors?.[0] || 'Không thể tạo tài khoản.');
  return payload.data || (payload as User);
}

export async function socialLogin(
  provider: 'google' | 'facebook',
  accessToken: string,
  signal?: AbortSignal,
): Promise<User> {
  const response = await fetch(`${API_URL}/auth/${provider}-login`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ accessToken }),
    signal,
  });
  const payload: ApiEnvelope<User> = await response.json().catch(() => ({}));
  if (!response.ok) {
    const providerName = provider === 'google' ? 'Google' : 'Facebook';
    throw new Error(
      payload.message || payload.errors?.[0] || `Không thể đăng nhập bằng ${providerName}.`,
    );
  }
  return payload.data || (payload as User);
}

export function refreshSession(): Promise<User> {
  const currentEpoch = getSessionEpoch();
  if (inFlightRefresh && inFlightRefresh.epoch === currentEpoch) {
    return inFlightRefresh.promise;
  }

  const refreshPromise: Promise<User> = (async (): Promise<User> => {
    const epoch = currentEpoch;
    const stored = readStoredSession();

    if (!stored?.refreshToken) {
      if (getSessionEpoch() === epoch) {
        clearStoredSession();
        notifySessionExpired();
      }
      throw new SessionExpiredError();
    }

    const response = await fetch(`${API_URL}/auth/refresh-token`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ refreshToken: stored.refreshToken })
    });

    const payload: ApiEnvelope<User> = await response.json().catch(() => ({}));

    if (response.status === 401 || response.status === 400) {
      if (getSessionEpoch() !== epoch) {
        throw new SessionExpiredError();
      }

      const latest = readStoredSession();
      if (latest?.refreshToken && latest.refreshToken !== stored.refreshToken) {
        notifySessionUpdated(latest);
        return latest;
      }

      clearStoredSession();
      notifySessionExpired();
      throw new SessionExpiredError(
        payload.message || 'Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.',
      );
    }

    if (!response.ok) {
      throw new Error(
        payload.message || payload.errors?.[0] || 'Không thể làm mới phiên đăng nhập.',
      );
    }

    const refreshed = payload.data || (payload as User);
    if (!refreshed?.accessToken) {
      throw new Error('Phản hồi làm mới phiên đăng nhập không hợp lệ.');
    }

    if (getSessionEpoch() !== epoch) {
      if (readStoredSession() === null) {
        void logoutSession({
          accessToken: refreshed.accessToken,
          refreshToken: refreshed.refreshToken,
        });
      }
      throw new SessionExpiredError();
    }

    writeStoredSession(refreshed);
    notifySessionUpdated(refreshed);
    return refreshed;
  })().finally(() => {
    if (inFlightRefresh?.promise === refreshPromise) {
      inFlightRefresh = null;
    }
  });

  inFlightRefresh = { epoch: currentEpoch, promise: refreshPromise };
  return refreshPromise;
}

export async function authenticatedFetch(path: string, init: RequestInit = {}): Promise<Response> {
  const epoch = getSessionEpoch();
  let session = readStoredSession();
  let refreshedBeforeRequest = false;

  if (!session?.accessToken && !session?.refreshToken) {
    if (getSessionEpoch() === epoch) {
      clearStoredSession();
      notifySessionExpired();
    }
    throw new SessionExpiredError();
  }

  if (!session.accessToken && session.refreshToken) {
    session = await refreshSession();
    refreshedBeforeRequest = true;
    if (getSessionEpoch() !== epoch || !session.accessToken) {
      throw new SessionExpiredError();
    }
  }

  const url = buildApiUrl(path);
  const response = await fetch(url, {
    ...init,
    headers: buildAuthHeaders(session.accessToken!, init.headers),
  });

  if (response.status !== 401) {
    return response;
  }

  if (getSessionEpoch() !== epoch) {
    throw new SessionExpiredError();
  }

  if (refreshedBeforeRequest) {
    clearStoredSession();
    notifySessionExpired();
    throw new SessionExpiredError();
  }

  const latestSession = readStoredSession();
  if (!latestSession?.refreshToken) {
    if (getSessionEpoch() === epoch) {
      clearStoredSession();
      notifySessionExpired();
    }
    throw new SessionExpiredError();
  }

  const refreshed = await refreshSession();
  if (getSessionEpoch() !== epoch || !refreshed.accessToken) {
    throw new SessionExpiredError();
  }

  const retriedResponse = await fetch(url, {
    ...init,
    headers: buildAuthHeaders(refreshed.accessToken, init.headers),
  });

  if (retriedResponse.status === 401) {
    if (getSessionEpoch() === epoch) {
      clearStoredSession();
      notifySessionExpired();
    }
    throw new SessionExpiredError();
  }

  return retriedResponse;
}

export async function getCurrentUser(): Promise<User> {
  const epoch = getSessionEpoch();
  const response = await authenticatedFetch('/auth/me', { method: 'GET' });
  const payload: ApiEnvelope<CurrentUser> = await response.json().catch(() => ({}));

  if (!response.ok) {
    throw new Error(
      payload.message || payload.errors?.[0] || 'Không thể xác thực phiên đăng nhập.',
    );
  }

  const profile = payload.data;
  if (!profile?.id) {
    throw new Error('Dữ liệu người dùng không hợp lệ.');
  }

  if (getSessionEpoch() !== epoch) {
    throw new SessionExpiredError();
  }

  const merged = mergeUserProfileIntoSession(profile);
  if (!merged) {
    throw new SessionExpiredError();
  }

  notifySessionUpdated(merged);
  return merged;
}

async function postLogout(
  accessToken: string,
  refreshToken: string | undefined,
  signal: AbortSignal,
): Promise<Response> {
  return fetch(`${API_URL}/auth/logout`, {
    method: 'POST',
    headers: {
      Authorization: `Bearer ${accessToken}`,
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ refreshToken: refreshToken ?? '' }),
    signal,
  });
}

export async function logoutSession(tokens: {
  accessToken?: string;
  refreshToken?: string;
}): Promise<void> {
  const accessToken = tokens.accessToken?.trim();
  const refreshToken = tokens.refreshToken?.trim();

  if (!accessToken && !refreshToken) {
    return;
  }

  const controller = new AbortController();
  const timeoutId = setTimeout(() => controller.abort(), LOGOUT_TIMEOUT_MS);

  try {
    let shouldFallbackRefresh = !accessToken && Boolean(refreshToken);

    if (accessToken) {
      const response = await postLogout(accessToken, refreshToken, controller.signal);
      if (response.ok) {
        return;
      }
      if (response.status === 401 && refreshToken) {
        shouldFallbackRefresh = true;
      }
    }

    if (shouldFallbackRefresh && refreshToken) {
      const refreshResponse = await fetch(`${API_URL}/auth/refresh-token`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ refreshToken }),
        signal: controller.signal,
      });

      if (!refreshResponse.ok) {
        return;
      }

      const payload: ApiEnvelope<User> = await refreshResponse.json().catch(() => ({}));
      const refreshed = payload.data || (payload as User);
      if (refreshed?.accessToken) {
        await postLogout(refreshed.accessToken, refreshed.refreshToken, controller.signal);
      }
    }
  } catch {
    // Best-effort revocation: ignore network, abort, and timeout errors.
  } finally {
    clearTimeout(timeoutId);
  }
}
