import React, { useCallback, useEffect, useState } from 'react';
import { api, ApiError } from './api/client';
import type { AuthResponse, UserProfileDto, WorkspaceDto } from './types/api';
import { DashboardView } from './views/DashboardView';
import { EditorView } from './views/EditorView';
import { LandingAuthView } from './views/LandingAuthView';
import { ShareViewerView } from './views/ShareViewerView';

interface ToastItem {
  id: number;
  message: string;
  kind: 'info' | 'success' | 'error';
}

type RouteMatch =
  | { kind: 'share'; token: string }
  | { kind: 'invite'; token: string }
  | { kind: 'editor'; workspaceId: string; drawingId: string }
  | { kind: 'dashboard' }
  | { kind: 'landing'; mode: 'login' | 'register' };

function parseRoute(pathname: string): RouteMatch {
  const share = pathname.match(/^\/s\/([^/]+)\/?$/);
  if (share) return { kind: 'share', token: decodeURIComponent(share[1]) };

  const invite = pathname.match(/^\/invite\/([^/]+)\/?$/);
  if (invite) return { kind: 'invite', token: decodeURIComponent(invite[1]) };

  const editor = pathname.match(/^\/editor\/([^/]+)\/([^/]+)\/?$/);
  if (editor) return { kind: 'editor', workspaceId: editor[1], drawingId: editor[2] };

  if (pathname.startsWith('/workspaces')) return { kind: 'dashboard' };
  if (pathname === '/register') return { kind: 'landing', mode: 'register' };
  return { kind: 'landing', mode: 'login' };
}

const THEME_KEY = 'd2dcad_saas_theme';

export const App: React.FC = () => {
  const [pathname, setPathname] = useState(window.location.pathname);
  const [darkTheme, setDarkTheme] = useState(() => localStorage.getItem(THEME_KEY) !== 'light');
  const [bootstrapping, setBootstrapping] = useState(true);
  const [user, setUser] = useState<UserProfileDto | null>(null);
  const [workspaces, setWorkspaces] = useState<WorkspaceDto[]>([]);
  const [activeWorkspaceId, setActiveWorkspaceId] = useState<string>('');
  const [pendingInviteToken, setPendingInviteToken] = useState<string | null>(() => {
    const initial = parseRoute(window.location.pathname);
    return initial.kind === 'invite' ? initial.token : null;
  });
  const [toasts, setToasts] = useState<ToastItem[]>([]);

  const notify = useCallback((message: string, kind: 'info' | 'success' | 'error' = 'info') => {
    const id = Date.now() + Math.random();
    setToasts((prev) => [...prev.slice(-3), { id, message, kind }]);
    window.setTimeout(() => {
      setToasts((prev) => prev.filter((item) => item.id !== id));
    }, 4000);
  }, []);

  const navigate = useCallback((nextPath: string, replace = false) => {
    if (replace) window.history.replaceState({}, '', nextPath);
    else window.history.pushState({}, '', nextPath);
    setPathname(nextPath);
  }, []);

  useEffect(() => {
    document.documentElement.setAttribute('data-theme', darkTheme ? 'dark' : 'light');
    localStorage.setItem(THEME_KEY, darkTheme ? 'dark' : 'light');
  }, [darkTheme]);

  useEffect(() => {
    const onPopState = () => setPathname(window.location.pathname);
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);

  useEffect(() => {
    api.setSessionExpiredHandler(() => {
      setUser(null);
      setWorkspaces([]);
      setActiveWorkspaceId('');
      navigate('/', true);
    });
    return () => api.setSessionExpiredHandler(null);
  }, [navigate]);

  const acceptInviteIfPending = useCallback(
    async (inviteTok: string | null, currentWorkspaces: WorkspaceDto[]) => {
      if (!inviteTok) return currentWorkspaces;
      try {
        const joined = await api.acceptInvitation(inviteTok);
        setPendingInviteToken(null);
        const merged = currentWorkspaces.some((w) => w.id === joined.id)
          ? currentWorkspaces.map((w) => (w.id === joined.id ? joined : w))
          : [...currentWorkspaces, joined];
        setWorkspaces(merged);
        setActiveWorkspaceId(joined.id);
        notify(`Joined workspace "${joined.name}"`, 'success');
        navigate('/workspaces', true);
        return merged;
      } catch (err) {
        setPendingInviteToken(null);
        notify(err instanceof ApiError ? err.message : 'Failed to accept invitation', 'error');
        return currentWorkspaces;
      }
    },
    [navigate, notify],
  );

  // Bootstrap existing JWT/Refresh session on initial load
  useEffect(() => {
    const route = parseRoute(window.location.pathname);
    if (route.kind === 'share') {
      setBootstrapping(false);
      return;
    }
    if (!api.hasStoredSession()) {
      setBootstrapping(false);
      return;
    }
    api
      .getMe()
      .then(async (auth) => {
        setUser(auth.user);
        setWorkspaces(auth.workspaces);
        if (auth.workspaces.length > 0) setActiveWorkspaceId(auth.workspaces[0].id);
        await acceptInviteIfPending(route.kind === 'invite' ? route.token : pendingInviteToken, auth.workspaces);
      })
      .catch(() => {
        api.clearTokens();
      })
      .finally(() => setBootstrapping(false));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const handleAuthenticated = async (auth: AuthResponse) => {
    setUser(auth.user);
    setWorkspaces(auth.workspaces);
    if (auth.workspaces.length > 0) setActiveWorkspaceId(auth.workspaces[0].id);
    const updated = await acceptInviteIfPending(pendingInviteToken, auth.workspaces);
    if (updated.length > 0 && !activeWorkspaceId) setActiveWorkspaceId(updated[0].id);
    navigate('/workspaces', true);
  };

  const handleLogout = async (revokeAll: boolean) => {
    await api.logout(revokeAll);
    setUser(null);
    setWorkspaces([]);
    setActiveWorkspaceId('');
    navigate('/', true);
  };

  const route = parseRoute(pathname);

  let content: React.ReactNode;
  if (route.kind === 'share') {
    content = (
      <ShareViewerView
        token={route.token}
        darkTheme={darkTheme}
        onToggleTheme={() => setDarkTheme((v) => !v)}
        onNotify={notify}
      />
    );
  } else if (bootstrapping) {
    content = (
      <div className="landing-page" style={{ alignItems: 'center', justifyContent: 'center' }}>
        <div style={{ color: 'var(--text-muted)' }}>Loading Direct2dCad Cloud...</div>
      </div>
    );
  } else if (!user) {
    content = (
      <LandingAuthView
        initialMode={route.kind === 'landing' ? route.mode : 'login'}
        pendingInviteToken={route.kind === 'invite' ? route.token : pendingInviteToken}
        darkTheme={darkTheme}
        onToggleTheme={() => setDarkTheme((v) => !v)}
        onAuthenticated={(auth) => void handleAuthenticated(auth)}
      />
    );
  } else if (route.kind === 'editor') {
    content = (
      <EditorView
        user={user}
        workspaceId={route.workspaceId}
        drawingId={route.drawingId}
        darkTheme={darkTheme}
        onToggleTheme={() => setDarkTheme((v) => !v)}
        onBack={() => navigate('/workspaces')}
        onNotify={notify}
      />
    );
  } else {
    content = (
      <DashboardView
        user={user}
        workspaces={workspaces}
        activeWorkspaceId={activeWorkspaceId || workspaces[0]?.id || ''}
        darkTheme={darkTheme}
        onToggleTheme={() => setDarkTheme((v) => !v)}
        onSelectWorkspace={setActiveWorkspaceId}
        onWorkspacesChanged={setWorkspaces}
        onUserChanged={setUser}
        onOpenEditor={(wsId, dId) => navigate(`/editor/${wsId}/${dId}`)}
        onLogout={(all) => void handleLogout(all)}
        onNotify={notify}
      />
    );
  }

  return (
    <>
      {content}
      <div className="toast-stack" aria-live="polite">
        {toasts.map((toast) => (
          <div key={toast.id} className={`toast ${toast.kind === 'error' ? 'toast-error' : toast.kind === 'success' ? 'toast-success' : ''}`}>
            {toast.message}
          </div>
        ))}
      </div>
    </>
  );
};
