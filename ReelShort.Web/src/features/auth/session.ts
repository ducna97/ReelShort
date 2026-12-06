import type { CurrentUser, User } from '../../types';

export const STORAGE_KEY = 'reelshort_user';

export interface SessionEventListeners {
  onUpdated?: (user: User) => void;
  onExpired?: () => void;
}

let sessionEpoch = 0;
const listeners = new Set<SessionEventListeners>();

export function getSessionEpoch(): number {
  return sessionEpoch;
}

export function bumpSessionEpoch(): number {
  sessionEpoch += 1;
  return sessionEpoch;
}

export function subscribeSessionEvents(listener: SessionEventListeners): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function notifySessionUpdated(user: User): void {
  listeners.forEach((listener) => {
    listener.onUpdated?.(user);
  });
}

export function notifySessionExpired(): void {
  listeners.forEach((listener) => {
    listener.onExpired?.();
  });
}

export function clearStoredSession(): void {
  try {
    localStorage.removeItem(STORAGE_KEY);
  } catch {
    // Ignore storage access failures.
  }
}

export function writeStoredSession(user: User): void {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(user));
  } catch {
    // Ignore storage quota/access failures.
  }
}

export function readStoredSession(): User | null {
  let raw: string | null;
  try {
    raw = localStorage.getItem(STORAGE_KEY);
  } catch {
    return null;
  }

  if (raw === null) {
    return null;
  }

  try {
    const parsed: unknown = JSON.parse(raw);
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      clearStoredSession();
      return null;
    }

    const record = parsed as Record<string, unknown>;
    const accessToken =
      typeof record.accessToken === 'string' && record.accessToken.trim().length > 0
        ? record.accessToken.trim()
        : undefined;
    const refreshToken =
      typeof record.refreshToken === 'string' && record.refreshToken.trim().length > 0
        ? record.refreshToken.trim()
        : undefined;

    if (!accessToken && !refreshToken) {
      clearStoredSession();
      return null;
    }

    return {
      ...(parsed as User),
      accessToken,
      refreshToken,
    };
  } catch {
    clearStoredSession();
    return null;
  }
}

export function mergeUserProfileIntoSession(profile: CurrentUser): User | null {
  const latest = readStoredSession();
  if (!latest) {
    return null;
  }

  const profileAvatar = profile.avatarUrl?.trim();
  const latestAvatar = latest.id === profile.id ? latest.avatarUrl?.trim() : undefined;

  const merged: User = {
    ...latest,
    id: profile.id,
    username: profile.username,
    email: profile.email,
    displayName: profile.displayName ?? undefined,
    avatarUrl: profileAvatar || latestAvatar || undefined,
    accessToken: latest.accessToken,
    refreshToken: latest.refreshToken,
    refreshTokenExpiryTime: latest.refreshTokenExpiryTime,
  };

  writeStoredSession(merged);
  return merged;
}

export function isJwtExpiredOrExpiringSoon(token?: string, bufferSeconds = 60): boolean {
  if (!token) {
    return true;
  }

  try {
    const parts = token.split('.');
    if (parts.length !== 3 || !parts[1]) {
      return true;
    }

    const base64 = parts[1].replace(/-/g, '+').replace(/_/g, '/');
    const padded = base64.padEnd(base64.length + ((4 - (base64.length % 4)) % 4), '=');
    const binary = atob(padded);
    const bytes = Uint8Array.from(binary, (char) => char.charCodeAt(0));
    const json = new TextDecoder().decode(bytes);
    const payload = JSON.parse(json) as { exp?: unknown };

    if (typeof payload.exp !== 'number' || !Number.isFinite(payload.exp)) {
      return true;
    }

    return payload.exp * 1000 <= Date.now() + bufferSeconds * 1000;
  } catch {
    return true;
  }
}
