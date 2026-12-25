import React, { useRef, useState } from 'react';
import {
  AlertTriangle,
  Bot,
  CheckCircle2,
  ClipboardList,
  Download,
  ImagePlus,
  Info,
  MapPin,
  MessageSquarePlus,
  Send,
  ShieldAlert,
  Sparkles,
  Wrench,
  X,
} from 'lucide-react';
import { api } from '../api/client';
import { useI18n } from '../i18n/translations';
import type {
  CadAiChatTurnDto,
  CadAiToolReceiptDto,
  CadAuditIssueDto,
  CadAuditResponse,
  CadBomResponse,
  CadSceneEntityDto,
  CadSceneLayerDto,
} from '../types/api';

interface AiCopilotPanelProps {
  workspaceId: string;
  drawingId: string;
  layers: CadSceneLayerDto[];
  entities: CadSceneEntityDto[];
  selectedEntityIds: number[];
  canEdit: boolean;
  onApplyMutation: (
    addedLayers: CadSceneLayerDto[],
    addedEntities: CadSceneEntityDto[],
    updatedEntities: CadSceneEntityDto[],
    deletedEntityIds: number[],
  ) => void;
  onAutoFixIssues: (issues: CadAuditIssueDto[]) => number;
  onFocusPoint: (wx: number, wy: number) => void;
  onPinIssueAsComment: (issue: CadAuditIssueDto) => Promise<void>;
  onNotify: (msg: string, kind?: 'info' | 'success' | 'error') => void;
}

interface ChatMessage {
  id: string;
  role: 'user' | 'assistant';
  content: string;
  imagePreview?: string | null;
  providerUsed?: string;
  modelUsed?: string;
  receipts?: CadAiToolReceiptDto[];
}

const QUICK_PROMPTS = [
  '画一个外径 120 中心孔 44 节圆 85 的 6 孔法兰',
  '画一块 180×110 的安装底板，四角带 4 个 10mm 螺栓孔',
  '画一个中心在 (0,0) 外接圆半径 60 的正六边形并标注',
  '统计当前图纸几何数量与孔位清单',
];

function downloadTextFile(filename: string, content: string, mime: string) {
  const blob = new Blob([content], { type: mime });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export const AiCopilotPanel: React.FC<AiCopilotPanelProps> = ({
  workspaceId,
  drawingId,
  layers,
  entities,
  selectedEntityIds,
  canEdit,
  onApplyMutation,
  onAutoFixIssues,
  onFocusPoint,
  onPinIssueAsComment,
  onNotify,
}) => {
  const { t } = useI18n();
  const [subTab, setSubTab] = useState<'chat' | 'audit' | 'bom'>('chat');
  const [messages, setMessages] = useState<ChatMessage[]>([
    {
      id: 'welcome',
      role: 'assistant',
      content: t('ai.welcome'),
      providerUsed: 'builtin',
    },
  ]);
  const [prompt, setPrompt] = useState('');
  const [sketchDataUrl, setSketchDataUrl] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [quota, setQuota] = useState<{ used: number; limit: number } | null>(null);

  const [auditResult, setAuditResult] = useState<CadAuditResponse | null>(null);
  const [auditBusy, setAuditBusy] = useState(false);

  const [bomResult, setBomResult] = useState<CadBomResponse | null>(null);
  const [bomBusy, setBomBusy] = useState(false);

  const fileRef = useRef<HTMLInputElement | null>(null);

  const handleSend = async (customPrompt?: string) => {
    const text = (customPrompt ?? prompt).trim();
    if ((!text && !sketchDataUrl) || busy) return;
    const finalPrompt = text || '根据上传的草图生成 2D CAD 矢量图元';

    const userMsg: ChatMessage = {
      id: `u-${Date.now()}`,
      role: 'user',
      content: finalPrompt,
      imagePreview: sketchDataUrl,
    };
    const history: CadAiChatTurnDto[] = messages
      .filter((m) => m.id !== 'welcome')
      .slice(-8)
      .map((m) => ({ role: m.role, content: m.content }));

    setMessages((prev) => [...prev, userMsg]);
    setPrompt('');
    const sentImage = sketchDataUrl;
    setSketchDataUrl(null);
    setBusy(true);

    try {
      const resp = await api.sendAiChat(workspaceId, drawingId, {
        prompt: finalPrompt,
        layers,
        entities,
        selectedEntityIds,
        history,
        sketchImageDataUrl: sentImage,
      });

      setQuota({ used: resp.dailyUsed, limit: resp.dailyLimit });
      setMessages((prev) => [
        ...prev,
        {
          id: `a-${Date.now()}`,
          role: 'assistant',
          content: resp.reply,
          providerUsed: resp.providerUsed,
          modelUsed: resp.modelUsed,
          receipts: resp.toolReceipts,
        },
      ]);

      const hasMutation =
        resp.addedLayers.length > 0 ||
        resp.addedEntities.length > 0 ||
        resp.updatedEntities.length > 0 ||
        resp.deletedEntityIds.length > 0;
      if (hasMutation) {
        if (canEdit) {
          onApplyMutation(resp.addedLayers, resp.addedEntities, resp.updatedEntities, resp.deletedEntityIds);
          onNotify(
            `AI applied +${resp.addedEntities.length} entities (Ctrl+Z to undo)`,
            'success',
          );
        } else {
          onNotify('Read-only mode: AI geometry changes were not applied.', 'info');
        }
      }
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'AI request failed';
      setMessages((prev) => [...prev, { id: `e-${Date.now()}`, role: 'assistant', content: `Error: ${msg}` }]);
      onNotify(msg, 'error');
    } finally {
      setBusy(false);
    }
  };

  const handleFileChange = (file: File | undefined) => {
    if (!file) return;
    if (!file.type.startsWith('image/')) {
      onNotify('Please select an image file (PNG/JPG/WebP).', 'error');
      return;
    }
    const reader = new FileReader();
    reader.onload = () => {
      if (typeof reader.result === 'string') setSketchDataUrl(reader.result);
    };
    reader.readAsDataURL(file);
  };

  const handleRunAudit = async () => {
    setAuditBusy(true);
    try {
      const res = await api.runAiAudit(workspaceId, drawingId, layers, entities);
      setAuditResult(res);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'DRC Audit failed', 'error');
    } finally {
      setAuditBusy(false);
    }
  };

  const handleRunBom = async () => {
    setBomBusy(true);
    try {
      const res = await api.computeAiBom(workspaceId, drawingId, layers, entities);
      setBomResult(res);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'BOM computation failed', 'error');
    } finally {
      setBomBusy(false);
    }
  };

  const autoFixableCount = auditResult?.issues.filter((i) => i.autoFixable).length ?? 0;

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 8, height: '100%', minHeight: 0 }} data-testid="ai-copilot-panel">
      {/* Sub-tabs */}
      <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr 1fr', gap: 4 }}>
        <button
          type="button"
          className={`btn btn-sm ${subTab === 'chat' ? 'btn-primary' : ''}`}
          style={{ justifyContent: 'center', fontSize: 11.5, padding: '5px 4px' }}
          onClick={() => setSubTab('chat')}
          data-testid="ai-subtab-chat"
        >
          <Bot size={12} />
          {t('ai.tabChat')}
        </button>
        <button
          type="button"
          className={`btn btn-sm ${subTab === 'audit' ? 'btn-primary' : ''}`}
          style={{ justifyContent: 'center', fontSize: 11.5, padding: '5px 4px' }}
          onClick={() => setSubTab('audit')}
          data-testid="ai-subtab-audit"
        >
          <ShieldAlert size={12} />
          {t('ai.tabAudit')}
        </button>
        <button
          type="button"
          className={`btn btn-sm ${subTab === 'bom' ? 'btn-primary' : ''}`}
          style={{ justifyContent: 'center', fontSize: 11.5, padding: '5px 4px' }}
          onClick={() => setSubTab('bom')}
          data-testid="ai-subtab-bom"
        >
          <ClipboardList size={12} />
          {t('ai.tabBom')}
        </button>
      </div>

      {subTab === 'chat' && (
        <>
          {quota && (
            <div style={{ display: 'flex', justifyContent: 'space-between', fontSize: 11, color: 'var(--text-muted)' }}>
              <span>{t('ai.dailyQuota')}</span>
              <span className="mono" data-testid="ai-quota-label">
                {quota.used} / {quota.limit}
              </span>
            </div>
          )}

          {/* Quick prompts */}
          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 4 }}>
            {QUICK_PROMPTS.map((q) => (
              <button
                key={q}
                type="button"
                className="btn btn-sm"
                style={{ fontSize: 10.5, padding: '3px 7px', textAlign: 'left', maxWidth: '100%' }}
                disabled={busy}
                onClick={() => void handleSend(q)}
              >
                <Sparkles size={10} color="var(--accent)" style={{ flexShrink: 0 }} />
                <span style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{q}</span>
              </button>
            ))}
          </div>

          {/* Messages */}
          <div style={{ flex: 1, overflowY: 'auto', display: 'flex', flexDirection: 'column', gap: 8, minHeight: 0, paddingRight: 2 }}>
            {messages.map((m) => (
              <div
                key={m.id}
                className={`ai-bubble ${m.role === 'user' ? 'ai-bubble-user' : 'ai-bubble-assistant'}`}
                data-testid={`ai-msg-${m.role}`}
              >
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 4, fontSize: 10.5, color: 'var(--text-dim)' }}>
                  <strong>{m.role === 'user' ? 'You' : 'AI CAD Copilot'}</strong>
                  {m.providerUsed && <span className="mono">{m.providerUsed}</span>}
                </div>
                {m.imagePreview && (
                  <img
                    src={m.imagePreview}
                    alt="Sketch"
                    style={{ width: '100%', maxHeight: 110, objectFit: 'contain', borderRadius: 6, marginBottom: 6, background: '#090d14' }}
                  />
                )}
                <div style={{ fontSize: 12, whiteSpace: 'pre-wrap', lineHeight: 1.5 }}>{m.content}</div>
                {m.receipts && m.receipts.length > 0 && (
                  <div style={{ marginTop: 6, display: 'flex', flexDirection: 'column', gap: 3 }}>
                    {m.receipts.map((r, i) => (
                      <div key={i} className="mono" style={{ fontSize: 10.5, color: r.succeeded ? 'var(--success)' : 'var(--warning)' }}>
                        {r.succeeded ? '✓' : '!'}{' '}
                        <strong>{r.tool}</strong>: {r.summary}
                      </div>
                    ))}
                  </div>
                )}
              </div>
            ))}
            {busy && (
              <div className="ai-bubble ai-bubble-assistant" style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                {t('ai.thinking')}
              </div>
            )}
          </div>

          {/* Sketch upload preview */}
          {sketchDataUrl && (
            <div style={{ position: 'relative', border: '1px solid var(--border)', borderRadius: 8, padding: 4, background: 'var(--bg-elevated)' }}>
              <img src={sketchDataUrl} alt="Upload preview" style={{ width: '100%', maxHeight: 72, objectFit: 'contain' }} />
              <button
                type="button"
                className="btn btn-icon"
                style={{ position: 'absolute', top: 4, right: 4, width: 22, height: 22 }}
                onClick={() => setSketchDataUrl(null)}
              >
                <X size={12} />
              </button>
            </div>
          )}

          {/* Input bar */}
          <form
            onSubmit={(e) => {
              e.preventDefault();
              void handleSend();
            }}
            style={{ display: 'flex', gap: 5, alignItems: 'center' }}
          >
            <input
              ref={fileRef}
              type="file"
              accept="image/*"
              style={{ display: 'none' }}
              onChange={(e) => {
                handleFileChange(e.target.files?.[0]);
                e.target.value = '';
              }}
            />
            <button
              type="button"
              className="btn btn-icon"
              style={{ width: 32, height: 32, flexShrink: 0 }}
              title={t('ai.uploadSketch')}
              onClick={() => fileRef.current?.click()}
              data-testid="ai-upload-sketch-btn"
            >
              <ImagePlus size={14} />
            </button>
            <input
              className="input"
              style={{ fontSize: 12, padding: '6px 9px', flex: 1 }}
              value={prompt}
              disabled={busy}
              onChange={(e) => setPrompt(e.target.value)}
              placeholder={t('ai.promptPlaceholder')}
              data-testid="ai-chat-input"
            />
            <button className="btn btn-primary btn-icon" style={{ width: 32, height: 32, flexShrink: 0 }} type="submit" disabled={busy} data-testid="ai-chat-send">
              <Send size={13} />
            </button>
          </form>
        </>
      )}

      {subTab === 'audit' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }} data-testid="ai-audit-panel">
          <div style={{ display: 'flex', gap: 6 }}>
            <button
              type="button"
              className="btn btn-primary btn-sm"
              style={{ flex: 1 }}
              disabled={auditBusy}
              onClick={() => void handleRunAudit()}
              data-testid="ai-run-audit-btn"
            >
              <ShieldAlert size={13} />
              {auditBusy ? t('common.loading') : t('ai.runAudit')}
            </button>
            {autoFixableCount > 0 && canEdit && (
              <button
                type="button"
                className="btn btn-sm"
                onClick={() => {
                  if (!auditResult) return;
                  const fixed = onAutoFixIssues(auditResult.issues);
                  if (fixed > 0) {
                    onNotify(`Auto-fixed ${fixed} entity issue(s)`, 'success');
                  }
                }}
                data-testid="ai-audit-autofix-btn"
              >
                <Wrench size={12} />
                {t('ai.autoFix')} ({autoFixableCount})
              </button>
            )}
          </div>

          {auditResult ? (
            <>
              <div className="panel-card" style={{ padding: 10, marginBottom: 0, display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                <div>
                  <div style={{ fontSize: 11, color: 'var(--text-muted)' }}>{t('ai.drcScore')}</div>
                  <div style={{ fontSize: 12, marginTop: 2 }}>{auditResult.summary}</div>
                </div>
                <span
                  className={`pill mono ${auditResult.score >= 85 ? 'pill-success' : auditResult.score >= 60 ? 'pill-warning' : 'pill-danger'}`}
                  style={{ fontSize: 14, fontWeight: 700, padding: '4px 10px' }}
                  data-testid="ai-audit-score"
                >
                  {auditResult.score}
                </span>
              </div>

              <div style={{ flex: 1, overflowY: 'auto', display: 'flex', flexDirection: 'column', gap: 8 }}>
                {auditResult.issues.length === 0 ? (
                  <div style={{ fontSize: 12.5, color: 'var(--success)', display: 'flex', alignItems: 'center', gap: 6 }}>
                    <CheckCircle2 size={15} />
                    {t('ai.noIssues')}
                  </div>
                ) : (
                  auditResult.issues.map((issue) => (
                    <div
                      key={issue.id}
                      data-testid="ai-audit-issue"
                      style={{
                        border: '1px solid var(--border)',
                        borderRadius: 9,
                        padding: 9,
                        background: 'var(--bg-elevated)',
                        display: 'flex',
                        flexDirection: 'column',
                        gap: 5,
                      }}
                    >
                      <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                        {issue.severity === 'error' ? (
                          <ShieldAlert size={13} color="var(--danger)" />
                        ) : issue.severity === 'warning' ? (
                          <AlertTriangle size={13} color="var(--warning)" />
                        ) : (
                          <Info size={13} color="var(--accent)" />
                        )}
                        <strong style={{ fontSize: 12, flex: 1 }}>{issue.title}</strong>
                        {issue.autoFixable && <span className="pill pill-accent" style={{ fontSize: 9.5 }}>Auto-Fix</span>}
                      </div>
                      <div style={{ fontSize: 11.5, color: 'var(--text-muted)', lineHeight: 1.45 }}>{issue.description}</div>
                      <div style={{ display: 'flex', gap: 5, marginTop: 2 }}>
                        {issue.worldX !== null && issue.worldX !== undefined && issue.worldY !== null && issue.worldY !== undefined && (
                          <button
                            type="button"
                            className="btn btn-sm"
                            style={{ fontSize: 11 }}
                            onClick={() => onFocusPoint(issue.worldX!, issue.worldY!)}
                          >
                            <MapPin size={11} />
                            ({issue.worldX.toFixed(0)}, {issue.worldY.toFixed(0)})
                          </button>
                        )}
                        <button
                          type="button"
                          className="btn btn-sm"
                          style={{ fontSize: 11, flex: 1 }}
                          onClick={() => void onPinIssueAsComment(issue)}
                          data-testid="ai-audit-pin-btn"
                        >
                          <MessageSquarePlus size={11} />
                          {t('ai.pinComment')}
                        </button>
                      </div>
                    </div>
                  ))
                )}
              </div>
            </>
          ) : (
            <div style={{ fontSize: 12, color: 'var(--text-muted)', lineHeight: 1.6 }}>{t('ai.auditHint')}</div>
          )}
        </div>
      )}

      {subTab === 'bom' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }} data-testid="ai-bom-panel">
          <div style={{ display: 'flex', gap: 6 }}>
            <button
              type="button"
              className="btn btn-primary btn-sm"
              style={{ flex: 1 }}
              disabled={bomBusy}
              onClick={() => void handleRunBom()}
              data-testid="ai-run-bom-btn"
            >
              <ClipboardList size={13} />
              {bomBusy ? t('common.loading') : t('ai.runBom')}
            </button>
          </div>

          {bomResult ? (
            <div style={{ flex: 1, overflowY: 'auto', display: 'flex', flexDirection: 'column', gap: 10 }}>
              <div className="panel-card" style={{ padding: 10, marginBottom: 0, display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8, fontSize: 11.5 }}>
                <div>
                  <div style={{ color: 'var(--text-dim)' }}>{t('ai.bomEnvelope')}</div>
                  <div className="mono" style={{ fontWeight: 700 }} data-testid="ai-bom-envelope">
                    {bomResult.envelopeWidth.toFixed(1)} × {bomResult.envelopeHeight.toFixed(1)}
                  </div>
                </div>
                <div>
                  <div style={{ color: 'var(--text-dim)' }}>{t('ai.bomLength')}</div>
                  <div className="mono" style={{ fontWeight: 700 }}>
                    {bomResult.totalLength.toFixed(1)} mm
                  </div>
                </div>
                <div>
                  <div style={{ color: 'var(--text-dim)' }}>{t('ai.bomArea')}</div>
                  <div className="mono" style={{ fontWeight: 700 }}>
                    {bomResult.totalArea.toFixed(1)} mm²
                  </div>
                </div>
                <div>
                  <div style={{ color: 'var(--text-dim)' }}>{t('editor.entities')}</div>
                  <div className="mono" style={{ fontWeight: 700 }}>
                    {bomResult.totalEntities}
                  </div>
                </div>
              </div>

              {bomResult.holeSchedule.length > 0 && (
                <div className="panel-card" style={{ padding: 10, marginBottom: 0 }}>
                  <div style={{ fontSize: 11.5, fontWeight: 700, marginBottom: 6 }}>{t('ai.holeSchedule')}</div>
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 4 }}>
                    {bomResult.holeSchedule.map((h, i) => (
                      <div key={i} style={{ display: 'flex', justifyContent: 'space-between', fontSize: 11.5 }} data-testid="ai-bom-hole-row">
                        <span className="mono" style={{ color: 'var(--accent)' }}>
                          Ø {h.diameter.toFixed(2)} mm
                        </span>
                        <span className="mono">
                          ×{h.count} · {h.layerName}
                        </span>
                      </div>
                    ))}
                  </div>
                </div>
              )}

              <div className="panel-card" style={{ padding: 10, marginBottom: 0 }}>
                <div style={{ fontSize: 11.5, fontWeight: 700, marginBottom: 6 }}>{t('ai.layerSummary')}</div>
                {bomResult.byLayer.map((row) => (
                  <div key={row.layerName} style={{ display: 'flex', justifyContent: 'space-between', fontSize: 11.5, padding: '2px 0' }}>
                    <span>{row.layerName}</span>
                    <span className="mono">
                      {row.entityCount} · {row.totalLength.toFixed(0)}mm
                    </span>
                  </div>
                ))}
              </div>

              <div style={{ display: 'flex', gap: 6 }}>
                <button
                  type="button"
                  className="btn btn-sm"
                  style={{ flex: 1 }}
                  onClick={() => downloadTextFile('drawing-bom.csv', bomResult.csv, 'text/csv;charset=utf-8')}
                  data-testid="ai-bom-csv-btn"
                >
                  <Download size={12} />
                  CSV
                </button>
                <button
                  type="button"
                  className="btn btn-sm"
                  style={{ flex: 1 }}
                  onClick={() => downloadTextFile('drawing-bom.md', bomResult.markdown, 'text/markdown;charset=utf-8')}
                  data-testid="ai-bom-md-btn"
                >
                  <Download size={12} />
                  Markdown
                </button>
              </div>
            </div>
          ) : (
            <div style={{ fontSize: 12, color: 'var(--text-muted)', lineHeight: 1.6 }}>{t('ai.bomHint')}</div>
          )}
        </div>
      )}
    </div>
  );
};
