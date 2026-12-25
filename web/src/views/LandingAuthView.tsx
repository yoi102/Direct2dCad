import React, { useEffect, useState } from 'react';
import { Compass, KeyRound, Layers, ShieldCheck, Share2, Sparkles, Zap } from 'lucide-react';
import { api, ApiError } from '../api/client';
import { TopUtilities } from '../components/TopUtilities';
import { useI18n } from '../i18n/translations';
import type { AuthResponse } from '../types/api';

interface LandingAuthViewProps {
  initialMode?: 'login' | 'register';
  pendingInviteToken?: string | null;
  darkTheme: boolean;
  onToggleTheme: () => void;
  onAuthenticated: (auth: AuthResponse) => void;
}

export const LandingAuthView: React.FC<LandingAuthViewProps> = ({
  initialMode = 'login',
  pendingInviteToken,
  darkTheme,
  onToggleTheme,
  onAuthenticated,
}) => {
  const { t } = useI18n();
  const [mode, setMode] = useState<'login' | 'register' | 'forgot' | 'reset'>(initialMode);
  const [email, setEmail] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [password, setPassword] = useState('');
  const [resetToken, setResetToken] = useState('');
  const [resetNewPassword, setResetNewPassword] = useState('');
  const [devResetToken, setDevResetToken] = useState<string | null>(null);
  const [infoBanner, setInfoBanner] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [demoCreds, setDemoCreds] = useState<{ email: string; password: string } | null>(null);

  useEffect(() => {
    api
      .getCapabilities()
      .then((cap) => {
        if (cap.demoAccountEmail && cap.demoAccountPassword) {
          setDemoCreds({ email: cap.demoAccountEmail, password: cap.demoAccountPassword });
        }
      })
      .catch(() => {});
  }, []);

  const handleDemoLogin = async () => {
    if (!demoCreds || busy) return;
    setError(null);
    setInfoBanner(null);
    setBusy(true);
    try {
      const auth = await api.login(demoCreds.email, demoCreds.password);
      onAuthenticated(auth);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : err instanceof Error ? err.message : 'Demo login failed');
    } finally {
      setBusy(false);
    }
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setError(null);
    setInfoBanner(null);
    setBusy(true);
    try {
      if (mode === 'forgot') {
        const res = await api.forgotPassword(email.trim());
        setDevResetToken(res.devResetToken ?? null);
        if (res.devResetToken) setResetToken(res.devResetToken);
        setInfoBanner(t('auth.resetSent'));
        setMode('reset');
        return;
      }
      if (mode === 'reset') {
        await api.resetPassword(resetToken.trim(), resetNewPassword);
        setInfoBanner(t('auth.resetDone'));
        setResetToken('');
        setResetNewPassword('');
        setDevResetToken(null);
        setMode('login');
        return;
      }
      const auth =
        mode === 'register'
          ? await api.register(email.trim(), displayName.trim(), password)
          : await api.login(email.trim(), password);
      onAuthenticated(auth);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : err instanceof Error ? err.message : 'Authentication failed');
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="landing-page" data-testid="landing-page">
      <header className="landing-nav">
        <div className="brand-lockup">
          <div className="brand-mark">
            <Compass size={18} />
          </div>
          <div>
            <div>{t('brand.name')}</div>
            <div style={{ fontSize: 11, fontWeight: 500, color: 'var(--text-muted)' }}>{t('brand.tag')}</div>
          </div>
        </div>
        <TopUtilities darkTheme={darkTheme} onToggleTheme={onToggleTheme} />
      </header>

      <main className="landing-main">
        <section>
          <div className="hero-badge">
            <Zap size={13} />
            <span>{t('landing.badge')}</span>
          </div>
          <h1 className="hero-title">{t('landing.title')}</h1>
          <p className="hero-subtitle">{t('landing.subtitle')}</p>

          <div className="feature-grid">
            <div className="feature-card">
              <Layers size={18} color="var(--accent)" />
              <h3>{t('landing.feat1.title')}</h3>
              <p>{t('landing.feat1.desc')}</p>
            </div>
            <div className="feature-card">
              <Share2 size={18} color="var(--success)" />
              <h3>{t('landing.feat2.title')}</h3>
              <p>{t('landing.feat2.desc')}</p>
            </div>
            <div className="feature-card">
              <ShieldCheck size={18} color="var(--warning)" />
              <h3>{t('landing.feat3.title')}</h3>
              <p>{t('landing.feat3.desc')}</p>
            </div>
          </div>
        </section>

        <section className="auth-card">
          {pendingInviteToken && <div className="alert-info">{t('auth.inviteBanner')}</div>}

          {(mode === 'login' || mode === 'register') ? (
            <div className="auth-tabs">
              <button
                type="button"
                className={`auth-tab ${mode === 'login' ? 'active' : ''}`}
                onClick={() => {
                  setMode('login');
                  setError(null);
                }}
                data-testid="tab-login"
              >
                {t('auth.login')}
              </button>
              <button
                type="button"
                className={`auth-tab ${mode === 'register' ? 'active' : ''}`}
                onClick={() => {
                  setMode('register');
                  setError(null);
                }}
                data-testid="tab-register"
              >
                {t('auth.register')}
              </button>
            </div>
          ) : (
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 14 }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 7, fontWeight: 700, fontSize: 15 }}>
                <KeyRound size={16} color="var(--accent)" />
                <span>{mode === 'forgot' ? t('auth.forgotTitle') : t('auth.resetTitle')}</span>
              </div>
              <button
                type="button"
                className="btn btn-ghost btn-sm"
                onClick={() => {
                  setMode('login');
                  setError(null);
                }}
              >
                {t('auth.backToLogin')}
              </button>
            </div>
          )}

          {infoBanner && (
            <div className="alert-info" data-testid="auth-info">
              {infoBanner}
            </div>
          )}

          {error && (
            <div className="alert-error" data-testid="auth-error">
              {error}
            </div>
          )}

          <form onSubmit={handleSubmit}>
            {(mode === 'login' || mode === 'register' || mode === 'forgot') && (
              <div className="field">
                <label>{t('auth.email')}</label>
                <input
                  className="input"
                  type="email"
                  required
                  autoComplete="email"
                  value={email}
                  onChange={(e) => setEmail(e.target.value)}
                  placeholder="engineer@company.com"
                  data-testid="auth-email"
                />
              </div>
            )}

            {mode === 'register' && (
              <div className="field">
                <label>{t('auth.displayName')}</label>
                <input
                  className="input"
                  required
                  value={displayName}
                  onChange={(e) => setDisplayName(e.target.value)}
                  placeholder="Alex Chen"
                  data-testid="auth-display-name"
                />
              </div>
            )}

            {(mode === 'login' || mode === 'register') && (
              <div className="field">
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <label>{t('auth.password')}</label>
                  {mode === 'login' && (
                    <button
                      type="button"
                      className="btn btn-ghost btn-sm"
                      style={{ padding: '0 4px', fontSize: 11.5, color: 'var(--accent)' }}
                      onClick={() => {
                        setMode('forgot');
                        setError(null);
                        setInfoBanner(null);
                      }}
                      data-testid="forgot-password-link"
                    >
                      {t('auth.forgotLink')}
                    </button>
                  )}
                </div>
                <input
                  className="input"
                  type="password"
                  required
                  minLength={6}
                  autoComplete={mode === 'register' ? 'new-password' : 'current-password'}
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  placeholder="••••••••"
                  data-testid="auth-password"
                />
              </div>
            )}

            {mode === 'reset' && (
              <>
                {devResetToken && (
                  <div className="alert-info mono" style={{ fontSize: 11, wordBreak: 'break-all' }} data-testid="dev-reset-token-box">
                    Dev Reset Token: {devResetToken}
                  </div>
                )}
                <div className="field">
                  <label>{t('auth.resetToken')}</label>
                  <input
                    className="input mono"
                    required
                    value={resetToken}
                    onChange={(e) => setResetToken(e.target.value)}
                    placeholder="Paste reset token"
                    data-testid="reset-token-input"
                  />
                </div>
                <div className="field">
                  <label>{t('account.newPassword')}</label>
                  <input
                    className="input"
                    type="password"
                    required
                    minLength={6}
                    value={resetNewPassword}
                    onChange={(e) => setResetNewPassword(e.target.value)}
                    placeholder="••••••••"
                    data-testid="reset-new-password-input"
                  />
                </div>
              </>
            )}

            <button className="btn btn-primary" type="submit" disabled={busy} style={{ width: '100%', padding: '10px 14px' }} data-testid="auth-submit">
              {busy
                ? t('common.loading')
                : mode === 'register'
                  ? t('auth.submitRegister')
                  : mode === 'forgot'
                    ? t('auth.sendReset')
                    : mode === 'reset'
                      ? t('auth.confirmReset')
                      : t('auth.submitLogin')}
            </button>
          </form>

          {demoCreds && (mode === 'login' || mode === 'register') && (
            <div
              style={{
                marginTop: 16,
                paddingTop: 14,
                borderTop: '1px solid var(--border)',
                display: 'flex',
                flexDirection: 'column',
                gap: 8,
              }}
              data-testid="demo-login-box"
            >
              <button
                type="button"
                className="btn"
                disabled={busy}
                style={{ width: '100%', justifyContent: 'center' }}
                onClick={() => void handleDemoLogin()}
                data-testid="demo-login-btn"
              >
                <Sparkles size={14} color="var(--accent)" />
                {t('auth.demoQuickLogin')}
              </button>
              <div className="mono" style={{ fontSize: 11.5, color: 'var(--text-muted)', textAlign: 'center' }}>
                {t('auth.demoHint')}: {demoCreds.email} / {demoCreds.password}
              </div>
            </div>
          )}
        </section>
      </main>
    </div>
  );
};
