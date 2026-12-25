import React, { useEffect, useRef, useState } from 'react';
import {
  CheckCircle2,
  Compass,
  Download,
  Eye,
  EyeOff,
  Lock,
  Maximize2,
  MessageSquare,
  MousePointer2,
  Ruler,
} from 'lucide-react';
import { api, ApiError } from '../api/client';
import { CadCanvasView, type CadCanvasHandle } from '../components/CadCanvasView';
import { TopUtilities } from '../components/TopUtilities';
import type { CadTool, EngineStatusSnapshot } from '../engine/cadEngine';
import { useI18n } from '../i18n/translations';
import type {
  CadSceneDocumentDto,
  CadSceneLayerDto,
  CloudExportFormat,
  DrawingCommentDto,
  PublicShareInfoDto,
} from '../types/api';

interface ShareViewerViewProps {
  token: string;
  darkTheme: boolean;
  onToggleTheme: () => void;
  onNotify: (msg: string, kind?: 'info' | 'success' | 'error') => void;
}

export const ShareViewerView: React.FC<ShareViewerViewProps> = ({
  token,
  darkTheme,
  onToggleTheme,
  onNotify,
}) => {
  const { t } = useI18n();
  const isEmbed = new URLSearchParams(window.location.search).get('embed') === '1';
  const canvasRef = useRef<CadCanvasHandle | null>(null);
  const [info, setInfo] = useState<PublicShareInfoDto | null>(null);
  const [shareAccessToken, setShareAccessToken] = useState<string | null>(null);
  const [password, setPassword] = useState('');
  const [unlockError, setUnlockError] = useState<string | null>(null);
  const [notFound, setNotFound] = useState(false);
  const [scene, setScene] = useState<CadSceneDocumentDto | null>(null);
  const [layers, setLayers] = useState<CadSceneLayerDto[]>([]);
  const [comments, setComments] = useState<DrawingCommentDto[]>([]);
  const [focusedCommentId, setFocusedCommentId] = useState<string | null>(null);
  const [tool, setTool] = useState<CadTool>('select');
  const [status, setStatus] = useState<EngineStatusSnapshot | null>(null);

  const loadScene = async (accessTok: string | null) => {
    const [loaded, commentList] = await Promise.all([
      api.getPublicShareScene(token, accessTok),
      api.getPublicShareComments(token, accessTok).catch(() => [] as DrawingCommentDto[]),
    ]);
    setScene(loaded);
    setLayers(loaded.layers);
    setComments(commentList);
    setTimeout(() => {
      const eng = canvasRef.current?.getEngine();
      if (eng) {
        eng.loadScene(loaded.layers, loaded.entities, loaded.bounds, true);
        eng.setComments(commentList, null);
      }
    }, 0);
  };

  useEffect(() => {
    let active = true;
    api
      .getPublicShareInfo(token)
      .then(async (meta) => {
        if (!active) return;
        setInfo(meta);
        if (!meta.requiresPassword) {
          await loadScene(null);
        }
      })
      .catch(() => {
        if (active) setNotFound(true);
      });
    return () => {
      active = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token]);

  const handleUnlock = async (e: React.FormEvent) => {
    e.preventDefault();
    setUnlockError(null);
    try {
      const unlocked = await api.unlockPublicShare(token, password);
      setShareAccessToken(unlocked.accessToken);
      await loadScene(unlocked.accessToken);
    } catch (err) {
      setUnlockError(err instanceof ApiError ? err.message : 'Incorrect password');
    }
  };

  const handleExport = async (fmt: CloudExportFormat) => {
    try {
      await api.downloadPublicExport(token, fmt, shareAccessToken);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Export failed', 'error');
    }
  };

  if (notFound) {
    return (
      <div className="landing-page" style={{ alignItems: 'center', justifyContent: 'center', padding: 24 }}>
        <div className="auth-card" style={{ maxWidth: 440, textAlign: 'center' }}>
          <Lock size={32} color="var(--danger)" />
          <h3>{t('viewer.notFound')}</h3>
        </div>
      </div>
    );
  }

  if (!info) {
    return (
      <div className="landing-page" style={{ alignItems: 'center', justifyContent: 'center' }}>
        <div style={{ color: 'var(--text-muted)' }}>{t('common.loading')}</div>
      </div>
    );
  }

  if (info.requiresPassword && !scene) {
    return (
      <div className="landing-page" data-testid="share-unlock-view">
        {!isEmbed && (
          <header className="landing-nav">
            <div className="brand-lockup">
              <div className="brand-mark">
                <Compass size={18} />
              </div>
              <span>{t('brand.name')}</span>
            </div>
            <TopUtilities darkTheme={darkTheme} onToggleTheme={onToggleTheme} />
          </header>
        )}
        <div style={{ flex: 1, display: 'grid', placeItems: 'center', padding: 24 }}>
          <div className="auth-card" style={{ width: 'min(420px, 100%)' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginBottom: 10 }}>
              <Lock size={20} color="var(--warning)" />
              <h3 style={{ margin: 0 }}>{t('viewer.unlockTitle')}</h3>
            </div>
            <p style={{ margin: '0 0 16px', fontSize: 13.5, color: 'var(--text-muted)' }}>
              <strong>{info.drawingName}</strong> · {info.workspaceName}
            </p>
            {unlockError && (
              <div className="alert-error" data-testid="unlock-error">
                {unlockError}
              </div>
            )}
            <form onSubmit={handleUnlock}>
              <div className="field">
                <label>{t('viewer.unlockDesc')}</label>
                <input
                  className="input"
                  type="password"
                  required
                  autoFocus
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  data-testid="share-unlock-password"
                />
              </div>
              <button className="btn btn-primary" type="submit" style={{ width: '100%' }} data-testid="share-unlock-btn">
                {t('viewer.unlockBtn')}
              </button>
            </form>
          </div>
        </div>
      </div>
    );
  }

  return (
    <div className="editor-shell" data-testid="share-viewer-canvas">
      {!isEmbed && (
        <header className="editor-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
            <div className="brand-mark" style={{ width: 28, height: 28 }}>
              <Compass size={15} />
            </div>
            <strong style={{ fontSize: 14 }}>{info.drawingName}</strong>
            <span className="pill pill-accent">v{info.version}</span>
            <span className="pill pill-success">{t('viewer.readOnlyBadge')}</span>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            {info.allowExport && (
              <>
                {(['pdf', 'png', 'svg', 'dxf'] as CloudExportFormat[]).map((fmt) => (
                  <button key={fmt} className="btn btn-sm" onClick={() => void handleExport(fmt)}>
                    <Download size={12} />
                    {fmt.toUpperCase()}
                  </button>
                ))}
              </>
            )}
            <TopUtilities darkTheme={darkTheme} onToggleTheme={onToggleTheme} />
          </div>
        </header>
      )}

      <div
        className={`editor-body ${isEmbed ? '' : 'viewer-layout'}`}
        style={isEmbed ? { gridTemplateColumns: '44px minmax(0, 1fr)' } : undefined}
      >
        <div className="tool-rail">
          <button
            className={`tool-btn ${tool === 'select' ? 'active' : ''}`}
            onClick={() => canvasRef.current?.getEngine()?.setTool('select')}
            title={t('tool.select')}
          >
            <MousePointer2 size={17} />
          </button>
          <button
            className={`tool-btn ${tool === 'measure' ? 'active' : ''}`}
            onClick={() => canvasRef.current?.getEngine()?.setTool('measure')}
            title={t('tool.measure')}
          >
            <Ruler size={17} />
          </button>
          <button
            className="tool-btn"
            onClick={() => canvasRef.current?.getEngine()?.zoomToFit()}
            title={t('editor.fit')}
          >
            <Maximize2 size={17} />
          </button>
        </div>

        {!isEmbed && (
          <aside className="editor-side">
            <div className="side-section-header">
              <span>
                {t('editor.layers')} ({layers.length})
              </span>
            </div>
            <div className="side-scroll" style={{ maxHeight: '48%', borderBottom: '1px solid var(--border)' }}>
              {layers.map((layer) => (
                <div key={layer.id} className="layer-row">
                  <button
                    className="btn btn-ghost btn-icon"
                    style={{ width: 24, height: 24 }}
                    onClick={() => {
                      canvasRef.current?.getEngine()?.updateLayer(layer.id, { isVisible: !layer.isVisible });
                    }}
                  >
                    {layer.isVisible ? <Eye size={13} /> : <EyeOff size={13} />}
                  </button>
                  <span style={{ width: 10, height: 10, borderRadius: 3, background: layer.colorHex, flexShrink: 0 }} />
                  <span style={{ flex: 1, overflow: 'hidden', textOverflow: 'ellipsis' }}>{layer.name}</span>
                </div>
              ))}
            </div>

            <div className="side-section-header">
              <span style={{ display: 'inline-flex', alignItems: 'center', gap: 5 }}>
                <MessageSquare size={12} />
                {t('editor.comments')} ({comments.length})
              </span>
            </div>
            <div className="side-scroll" data-testid="share-comments-list">
              {comments.map((c, idx) => (
                <div
                  key={c.id}
                  className={`entity-row ${focusedCommentId === c.id ? 'active' : ''}`}
                  style={{ flexDirection: 'column', alignItems: 'stretch', gap: 4, padding: 8 }}
                  onClick={() => {
                    setFocusedCommentId(c.id);
                    const eng = canvasRef.current?.getEngine();
                    eng?.setComments(comments, c.id);
                    if (c.worldX !== null && c.worldX !== undefined && c.worldY !== null && c.worldY !== undefined) {
                      eng?.focusWorldPoint(c.worldX, c.worldY);
                    }
                  }}
                >
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', fontSize: 11.5 }}>
                    <strong>
                      #{idx + 1} {c.authorName}
                    </strong>
                    {c.isResolved && <CheckCircle2 size={12} color="var(--success)" />}
                  </div>
                  <div style={{ fontSize: 12, color: 'var(--text-muted)', whiteSpace: 'pre-wrap' }}>{c.body}</div>
                </div>
              ))}
            </div>
          </aside>
        )}

        <div className="canvas-stage">
          <div style={{ position: 'relative', flex: 1, minHeight: 0, display: 'flex' }}>
            <CadCanvasView
              ref={canvasRef}
              darkTheme={darkTheme}
              callbacks={{
                onSceneChanged: (_e, l) => setLayers(l),
                onStatusChanged: setStatus,
                onToolChanged: setTool,
                onCommentPinClicked: (id) => {
                  setFocusedCommentId(id);
                  canvasRef.current?.getEngine()?.setComments(comments, id);
                },
              }}
              onEngineReady={(engine) => {
                if (scene) {
                  engine.loadScene(scene.layers, scene.entities, scene.bounds, true);
                  engine.setComments(comments, focusedCommentId);
                }
              }}
            />
            {isEmbed && (
              <div
                style={{
                  position: 'absolute',
                  top: 10,
                  left: 10,
                  padding: '5px 10px',
                  borderRadius: 8,
                  background: 'rgba(15, 23, 42, 0.85)',
                  border: '1px solid rgba(148,163,184,0.28)',
                  fontSize: 12,
                  color: '#f1f5f9',
                }}
                data-testid="embed-badge"
              >
                <strong>{info.drawingName}</strong> · v{info.version}
              </div>
            )}
            {status && (
              <div className="canvas-hud mono">
                <span>
                  X: {status.worldX.toFixed(1)} Y: {status.worldY.toFixed(1)}
                </span>
                <span>·</span>
                <span>{(status.zoom * 100).toFixed(0)}%</span>
                <span>·</span>
                <span>{status.entityCount} entities</span>
                {status.measureSummary && (
                  <>
                    <span>·</span>
                    <span style={{ color: '#fbbf24' }}>{status.measureSummary}</span>
                  </>
                )}
              </div>
            )}
          </div>
        </div>
      </div>
    </div>
  );
};
