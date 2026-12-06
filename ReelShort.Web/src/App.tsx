import { useEffect, useState } from 'react';
import { getCurrentUser, logoutSession, SessionExpiredError } from './api';
import AuthModal from './features/auth/AuthModal';
import {
  bumpSessionEpoch,
  clearStoredSession,
  getSessionEpoch,
  isJwtExpiredOrExpiringSoon,
  readStoredSession,
  STORAGE_KEY,
  subscribeSessionEvents,
  writeStoredSession,
} from './features/auth/session';
import Feed from './features/feed/Feed';
import Profile from './features/profile/Profile';
import MobileNav from './components/layout/MobileNav';
import Sidebar from './components/layout/Sidebar';
import type { Page, User } from './types';

export default function App() {
  const [page, setPage] = useState<Page>('home');
  const [authOpen, setAuthOpen] = useState(false);
  const [user, setUser] = useState<User | null>(null);
  const [authChecking, setAuthChecking] = useState<boolean>(() => Boolean(readStoredSession()));

  useEffect(() => {
    const stored = readStoredSession();
    if (!stored) {
      setAuthChecking(false);
      return;
    }

    let active = true;
    const epoch = getSessionEpoch();

    getCurrentUser()
      .then((verifiedUser) => {
        if (active && getSessionEpoch() === epoch) {
          setUser(verifiedUser);
        }
      })
      .catch((error: unknown) => {
        if (error instanceof SessionExpiredError && active && getSessionEpoch() === epoch) {
          setUser(null);
        }
      })
      .finally(() => {
        if (active && getSessionEpoch() === epoch) {
          setAuthChecking(false);
        }
      });

    return () => {
      active = false;
    };
  }, []);

  useEffect(() => {
    return subscribeSessionEvents({
      onUpdated: (nextUser) => setUser(nextUser),
      onExpired: () => setUser(null),
    });
  }, []);

  useEffect(() => {
    const handleStorage = (event: StorageEvent) => {
      if (event.key === STORAGE_KEY || event.key === null) {
        bumpSessionEpoch();
        setUser(readStoredSession());
        setAuthChecking(false);
      }
    };

    window.addEventListener('storage', handleStorage);
    return () => window.removeEventListener('storage', handleStorage);
  }, []);

  useEffect(() => {
    if (!user) {
      return;
    }

    const handleVisibilityChange = () => {
      if (document.visibilityState === 'visible' && isJwtExpiredOrExpiringSoon(user.accessToken)) {
        void getCurrentUser().catch(() => undefined);
      }
    };

    document.addEventListener('visibilitychange', handleVisibilityChange);
    return () => document.removeEventListener('visibilitychange', handleVisibilityChange);
  }, [user]);

  const saveUser = (value: User) => {
    bumpSessionEpoch();
    writeStoredSession(value);
    setUser(value);
    setAuthChecking(false);
    setAuthOpen(false);
  };

  const logout = () => {
    const snapshot = readStoredSession() ?? user;
    bumpSessionEpoch();
    clearStoredSession();
    setUser(null);
    setAuthChecking(false);
    setPage('home');

    if (snapshot?.accessToken || snapshot?.refreshToken) {
      void logoutSession({
        accessToken: snapshot.accessToken,
        refreshToken: snapshot.refreshToken,
      });
    }
  };

  return (
    <div className="app">
      <Sidebar
        page={page}
        onNavigate={setPage}
        user={user}
        authChecking={authChecking}
        onLogin={() => setAuthOpen(true)}
        onLogout={logout}
      />
      {page === 'profile' ? (
        <Profile user={user} onLogin={() => setAuthOpen(true)} />
      ) : (
        <Feed user={user} onLogin={() => !user && setAuthOpen(true)} />
      )}
      <MobileNav onNavigate={setPage} onCreate={() => setAuthOpen(true)} />
      {authOpen && <AuthModal onClose={() => setAuthOpen(false)} onSuccess={saveUser} />}
    </div>
  );
}
