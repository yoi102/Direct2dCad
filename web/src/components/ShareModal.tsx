import React, { useEffect, useState } from 'react';
import { Code2, Copy, ExternalLink, Link2, Lock, Trash2, X } from 'lucide-react';
import { api, ApiError } from '../api/client';
import { useI18n } from '../i18n/translations';
import type { DrawingShareLinkDto } from '../types/api';

interface ShareModalProps {
  workspaceId: string;
  drawingId: string;
  drawingName: string;
  onClose: () => void;
  onNotify: (msg: string, kind?: 'info' | 'success' | 'error') => void;
}

export const ShareModal: React.FC<ShareModalProps> = ({
  workspaceId,
  drawingId,
  drawingName,
  onClose,
  onNotify,
}) => {
  const { t } = useI18n();
  const [links, setLinks] = useState<DrawingShareLinkDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [label, setLabel] = useState('');
  const [password, setPassword] = useState('');
  const [expiresHours, setExpiresHours] = useState('');
  const [allowExport, setAllowExport] = useState(true);
  const [busy, setBusy] = useState(false);

  const loadLinks = async () => {
    setLoading(true);
    try {
      const list = await api.listShareLinks(workspaceId, drawingId);
      setLinks(list);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load shares', 'error');
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void loadLinks();
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspaceId, drawingId]);

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    try {
      const parsedExp = expiresHours.trim() ? Number(expiresHours.trim()) : undefined;
      const created = await api.createShareLink(workspaceId, drawingId, {
        label: label.trim() || undefined,
        password: password || undefined,
        expiresInHours: parsedExp && parsedExp > 0 ? parsedExp : undefined,
        allowExport,
      });
      setLinks((prev) => [created, ...prev]);
      setLabel('');
      setPassword('');
      setExpiresHours('');
      onNotify(t('share.create'), 'success');
    } catch (err) {
      onNotify(err instanceof ApiError ? err.message : 'Failed to create share link', 'error');
    } finally {
      setBusy(false);
    }
  };

  const handleRevoke = async (id: string) => {
    try {
      await api.revokeShareLink(workspaceId, drawingId, id);
      setLinks((prev) => prev.filter((l) => l.id !== id));
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to revoke', 'error');
    }
  };

  const fullUrl = (path: string) => `${location.origin}${path}`;

  const copyLink = async (path: string) => {
    try {
      await navigator.clipboard.writeText(fullUrl(path));
      onNotify(t('common.copied'), 'success');
    } catch {
      onNotify(fullUrl(path), 'info');
    }
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-card" onClick={(e) => e.stopPropagation()} data-testid="share-modal">
        <div className="modal-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <Link2 size={18} color="var(--accent)" />
            <h3>
              {t('share.title')} · {drawingName}
            </h3>
          </div>
          <button className="btn btn-ghost btn-icon" onClick={onClose} aria-label="Close" data-testid="share-modal-close">
            <X size={16} />
          </button>
        </div>

        <form onSubmit={handleCreate}>
          <div className="field">
            <label>{t('share.label')}</label>
            <input
              className="input"
              value={label}
              onChange={(e) => setLabel(e.target.value)}
              placeholder="Client Review / External Vendor"
              data-testid="share-label-input"
            />
          </div>
          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 12 }}>
            <div className="field">
              <label>{t('share.password')}</label>
              <input
                className="input"
                type="password"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                placeholder="Optional"
                data-testid="share-password-input"
              />
            </div>
            <div className="field">
              <label>{t('share.expires')}</label>
              <input
                className="input"
                type="number"
                min={1}
                value={expiresHours}
                onChange={(e) => setExpiresHours(e.target.value)}
                placeholder="24 / 168"
              />
            </div>
          </div>

          <label style={{ display: 'flex', alignItems: 'center', gap: 8, fontSize: 13, marginBottom: 14, cursor: 'pointer' }}>
            <input type="checkbox" checked={allowExport} onChange={(e) => setAllowExport(e.target.checked)} />
            <span>{t('share.allowExport')}</span>
          </label>

          <button className="btn btn-primary" type="submit" disabled={busy} style={{ width: '100%' }} data-testid="create-share-btn">
            <Link2 size={15} />
            {t('share.create')}
          </button>
        </form>

        <div style={{ marginTop: 22 }}>
          <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--text-muted)', marginBottom: 10, textTransform: 'uppercase' }}>
            {t('share.activeLinks')} ({links.length})
          </div>
          {loading ? (
            <div style={{ color: 'var(--text-muted)', fontSize: 13 }}>{t('common.loading')}</div>
          ) : links.length === 0 ? (
            <div style={{ color: 'var(--text-muted)', fontSize: 13 }}>{t('share.noLinks')}</div>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
              {links.map((link) => (
                <div
                  key={link.id}
                  data-testid="share-link-item"
                  style={{
                    border: '1px solid var(--border)',
                    borderRadius: 10,
                    padding: 12,
                    background: 'var(--bg-elevated)',
                    display: 'flex',
                    flexDirection: 'column',
                    gap: 8,
                  }}
                >
                  <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8 }}>
                    <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap' }}>
                      <strong style={{ fontSize: 13 }}>{link.label || link.token.slice(0, 10)}</strong>
                      <span className={`pill ${link.requiresPassword ? 'pill-warning' : 'pill-success'}`}>
                        {link.requiresPassword && <Lock size={11} />}
                        {link.requiresPassword ? t('share.passwordProtected') : t('share.public')}
                      </span>
                      <span className="pill">
                        {link.viewCount} {t('share.views')}
                      </span>
                    </div>
                    <button className="btn btn-danger btn-sm" onClick={() => void handleRevoke(link.id)}>
                      <Trash2 size={13} />
                    </button>
                  </div>
                  <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                    <input className="input mono" style={{ fontSize: 11.5, padding: '6px 8px' }} readOnly value={fullUrl(link.sharePath)} data-testid="share-url-value" />
                    <button className="btn btn-sm" onClick={() => void copyLink(link.sharePath)}>
                      <Copy size={13} />
                      {t('share.copy')}
                    </button>
                    <button
                      className="btn btn-sm"
                      title={t('share.copyEmbed')}
                      onClick={() => {
                        const snippet = `<iframe src="${fullUrl(link.sharePath)}?embed=1" width="100%" height="560" style="border:0;border-radius:10px" allowfullscreen></iframe>`;
                        navigator.clipboard?.writeText(snippet).catch(() => {});
                        onNotify(t('common.copied'), 'success');
                      }}
                    >
                      <Code2 size={13} />
                    </button>
                    <a className="btn btn-sm" href={link.sharePath} target="_blank" rel="noreferrer">
                      <ExternalLink size={13} />
                    </a>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      </div>
    </div>
  );
};
