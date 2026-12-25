import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  Activity,
  ArrowDownToLine,
  ArrowLeft,
  ArrowUpRight,
  ArrowUpToLine,
  Bot,
  Box,
  CheckCircle2,
  ChevronUp,
  Circle,
  CircleDot,
  Compass,
  Copy as CopyIcon,
  CornerUpRight,
  Download,
  Expand,
  Eye,
  EyeOff,
  FlipHorizontal2,
  Gauge,
  Grid,
  Grid3X3,
  Hash,
  Hexagon,
  History,
  Layers as LayersIcon,
  Link,
  Lock,
  Magnet,
  Maximize2,
  MessageSquare,
  MessageSquarePlus,
  Minus,
  MousePointer2,
  Move,
  MoveDiagonal2,
  Paintbrush,
  PencilRuler,
  Pentagon,
  Plus,
  Redo2,
  RotateCcw,
  RotateCw,
  Ruler,
  Save,
  Scissors,
  Share2,
  Slash,
  SlidersHorizontal,
  Snowflake,
  Spline,
  Square,
  Terminal,
  Trash2,
  Type,
  Undo2,
  Ungroup,
  Unlock,
  Users,
  X,
} from 'lucide-react';
import { api, ApiError, SignalRCollabClient } from '../api/client';
import { AiCopilotPanel } from '../components/AiCopilotPanel';
import { ArrayModal } from '../components/ArrayModal';
import { BlockLibraryModal } from '../components/BlockLibraryModal';
import { CadCanvasView, type CadCanvasHandle } from '../components/CadCanvasView';
import { CanvasContextMenu } from '../components/CanvasContextMenu';
import { DynamicInputOverlay } from '../components/DynamicInputOverlay';
import { LayerManagerModal } from '../components/LayerManagerModal';
import { ShareModal } from '../components/ShareModal';
import { TopUtilities } from '../components/TopUtilities';
import { searchCadCommands } from '../engine/cadCommands';
import type {
  CadBlockDef,
  CadTool,
  CanvasContextMenuRequest,
  DynamicInputState,
  EngineStatusSnapshot,
  OsnapConfig,
} from '../engine/cadEngine';
import { computeEntityMetrics } from '../engine/cadTransforms';
import { useI18n } from '../i18n/translations';
import type {
  CadAuditIssueDto,
  CadFillPattern,
  CadLineType,
  CadSceneDocumentDto,
  CadSceneEntityDto,
  CadSceneLayerDto,
  CloudExportFormat,
  DrawingCommentDto,
  DrawingLockDto,
  DrawingPresenceDto,
  DrawingRevisionDto,
  UserProfileDto,
} from '../types/api';

interface EditorViewProps {
  user: UserProfileDto;
  workspaceId: string;
  drawingId: string;
  darkTheme: boolean;
  onToggleTheme: () => void;
  onBack: () => void;
  onNotify: (msg: string, kind?: 'info' | 'success' | 'error') => void;
}

export const EditorView: React.FC<EditorViewProps> = ({
  user,
  workspaceId,
  drawingId,
  darkTheme,
  onToggleTheme,
  onBack,
  onNotify,
}) => {
  const { t, locale } = useI18n();
  const canvasRef = useRef<CadCanvasHandle | null>(null);
  const collabRef = useRef<SignalRCollabClient | null>(null);
  const logEndRef = useRef<HTMLDivElement | null>(null);

  const [sceneMeta, setSceneMeta] = useState<CadSceneDocumentDto | null>(null);
  const [version, setVersion] = useState(1);
  const [activeLock, setActiveLock] = useState<DrawingLockDto | null>(null);
  const [layers, setLayers] = useState<CadSceneLayerDto[]>([]);
  const [entities, setEntities] = useState<CadSceneEntityDto[]>([]);
  const [comments, setComments] = useState<DrawingCommentDto[]>([]);
  const [focusedCommentId, setFocusedCommentId] = useState<string | null>(null);
  const [rightTab, setRightTab] = useState<'inspector' | 'comments' | 'ai'>('inspector');
  const [activeLayerId, setActiveLayerId] = useState(1);
  const [selectedIds, setSelectedIds] = useState<number[]>([]);
  const [tool, setTool] = useState<CadTool>('select');
  const [dirty, setDirty] = useState(false);
  const [saving, setSaving] = useState(false);
  const [gridOn, setGridOn] = useState(true);
  const [snapOn, setSnapOn] = useState(true);
  const [orthoOn, setOrthoOn] = useState(false);
  const [polarOn, setPolarOn] = useState(true);
  const [polarInc, setPolarInc] = useState(30);
  const [dynOn, setDynOn] = useState(true);
  const [osnap, setOsnap] = useState<OsnapConfig>({
    endpoint: true,
    midpoint: true,
    center: true,
    quadrant: true,
    intersection: true,
    perpendicular: true,
    grid: true,
  });
  const [showOsnapMenu, setShowOsnapMenu] = useState(false);
  const [dynState, setDynState] = useState<DynamicInputState | null>(null);
  const [contextMenu, setContextMenu] = useState<CanvasContextMenuRequest | null>(null);
  const [status, setStatus] = useState<EngineStatusSnapshot | null>(null);
  const [commandInput, setCommandInput] = useState('');
  const [commandHint, setCommandHint] = useState('');
  const [cmdHistory, setCmdHistory] = useState<string[]>([]);
  const [cmdHistoryIdx, setCmdHistoryIdx] = useState(-1);
  const [autoIdx, setAutoIdx] = useState(0);
  const [cmdLog, setCmdLog] = useState<{ id: number; text: string; kind: 'cmd' | 'info' | 'warn' }[]>([]);
  const [showCmdLog, setShowCmdLog] = useState(false);
  const [collaborators, setCollaborators] = useState<DrawingPresenceDto[]>([]);

  // Modals / Drawers
  const [showShare, setShowShare] = useState(false);
  const [showHistory, setShowHistory] = useState(false);
  const [showExport, setShowExport] = useState(false);
  const [showLayerManager, setShowLayerManager] = useState(false);
  const [showArrayModal, setShowArrayModal] = useState(false);
  const [showBlockLibrary, setShowBlockLibrary] = useState(false);
  const [blocks, setBlocks] = useState<CadBlockDef[]>([]);
  const [revisions, setRevisions] = useState<DrawingRevisionDto[]>([]);
  const [textModal, setTextModal] = useState<{ x: number; y: number; text: string; height: number } | null>(null);
  const [commentPinModal, setCommentPinModal] = useState<{ x: number; y: number; body: string } | null>(null);
  const [newGeneralComment, setNewGeneralComment] = useState('');
  const [conflictBanner, setConflictBanner] = useState<string | null>(null);

  const lockedByOther = Boolean(activeLock && activeLock.holderUserId !== user.id);
  const canEdit = Boolean(sceneMeta?.canEdit && !lockedByOther);

  const syncCommentsToCanvas = (list: DrawingCommentDto[], focused: string | null) => {
    canvasRef.current?.getEngine()?.setComments(list, focused);
  };

  const loadDrawing = async (targetVersion?: number) => {
    try {
      const [summary, scene, commentList] = await Promise.all([
        api.getDrawing(workspaceId, drawingId),
        api.getDrawingScene(workspaceId, drawingId, targetVersion),
        api.listComments(workspaceId, drawingId).catch(() => [] as DrawingCommentDto[]),
      ]);
      setSceneMeta(scene);
      setVersion(scene.version);
      setActiveLock(summary.activeLock ?? null);
      setLayers(scene.layers);
      setEntities(scene.entities);
      setComments(commentList);
      if (scene.layers.length > 0) setActiveLayerId(scene.layers[0].id);
      setDirty(false);
      setConflictBanner(null);

      const readOnly = !(scene.canEdit && !(summary.activeLock && summary.activeLock.holderUserId !== user.id));
      const eng = canvasRef.current?.getEngine();
      eng?.loadScene(scene.layers, scene.entities, scene.bounds, readOnly);
      eng?.setComments(commentList, null);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load drawing', 'error');
    }
  };

  useEffect(() => {
    void loadDrawing();
    const token = api.getAccessToken();
    if (token) {
      const client = new SignalRCollabClient();
      client.onPresence = (evt) => {
        setCollaborators(evt.collaborators);
        canvasRef.current?.getEngine()?.setCollaborators(evt.collaborators, user.id);
      };
      client.onLockChanged = (evt) => {
        setActiveLock(evt.lock ?? null);
      };
      client.onDrawingChanged = (evt) => {
        if (evt.updatedByUserId !== user.id) {
          setConflictBanner(`${evt.updatedByName} saved v${evt.version}.`);
          onNotify(`${evt.updatedByName} saved v${evt.version}`, 'info');
        }
      };
      client.onScenePatch = (evt) => {
        if (evt.actorUserId !== user.id) {
          canvasRef.current?.getEngine()?.applyRemoteScenePatch(evt);
        }
      };
      client.connect(token, workspaceId, drawingId);
      collabRef.current = client;
    }

    return () => {
      collabRef.current?.dispose();
      collabRef.current = null;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspaceId, drawingId]);

  useEffect(() => {
    canvasRef.current?.getEngine()?.setReadOnly(!canEdit);
  }, [canEdit]);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
        e.preventDefault();
        if (canEdit) void handleSave();
      } else if (e.key === 'F2') {
        e.preventDefault();
        setShowCmdLog((v) => !v);
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  });

  useEffect(() => {
    if (showCmdLog) logEndRef.current?.scrollIntoView({ behavior: 'smooth' });
  }, [cmdLog, showCmdLog]);

  const suggestions = useMemo(() => searchCadCommands(commandInput, 7), [commandInput]);

  useEffect(() => {
    setAutoIdx(0);
  }, [commandInput]);

  const runCommandText = (raw: string) => {
    const trimmed = raw.trim();
    if (!trimmed) return;
    setCmdHistory((prev) => [trimmed, ...prev.filter((x) => x !== trimmed)].slice(0, 40));
    setCmdHistoryIdx(-1);
    canvasRef.current?.getEngine()?.executeCommand(trimmed);
    setCommandInput('');
  };

  const handleContextAction = (action: string) => {
    const eng = canvasRef.current?.getEngine();
    if (!eng) return;
    if (action === 'finish') eng.finishActiveDraft(false);
    else if (action === 'close-polyline') eng.finishActiveDraft(true);
    else if (action === 'undo-point') eng.undoLastDraftPoint();
    else if (action === 'cancel') eng.cancelActiveAction();
    else if (action === 'move') eng.setTool('move');
    else if (action === 'copy') eng.setTool('copy');
    else if (action === 'rotate') eng.setTool('rotate');
    else if (action === 'mirror') eng.setTool('mirror');
    else if (action === 'scale') eng.setTool('scale');
    else if (action === 'offset') eng.setTool('offset');
    else if (action === 'array') setShowArrayModal(true);
    else if (action === 'clipboard-copy') eng.copySelectedToClipboard(false);
    else if (action === 'clipboard-cut') eng.copySelectedToClipboard(true);
    else if (action === 'clipboard-paste') {
      eng.pasteFromClipboard(contextMenu ? { x: contextMenu.worldX, y: contextMenu.worldY } : undefined);
    } else if (action === 'create-block' || action === 'block-library') {
      setBlocks(eng.listBlocks());
      setShowBlockLibrary(true);
    } else if (action === 'bring-front') eng.bringSelectedToFront();
    else if (action === 'send-back') eng.sendSelectedToBack();
    else if (action === 'duplicate') eng.duplicateSelected();
    else if (action === 'explode') eng.explodeSelected();
    else if (action === 'join') eng.joinSelected();
    else if (action === 'matchprop') eng.setTool('matchprop');
    else if (action === 'move-active-layer') eng.moveSelectedToLayer(activeLayerId);
    else if (action === 'isolate-layer') eng.isolateLayer();
    else if (action === 'unisolate-layer') eng.unisolateLayers();
    else if (action === 'zoom-selected') eng.zoomToSelected();
    else if (action === 'inspect') setRightTab('inspector');
    else if (action === 'open-ai') setRightTab('ai');
    else if (action === 'delete') eng.deleteSelected();
    else if (action === 'repeat') eng.repeatLastCommand();
    else if (action === 'tool-line') eng.setTool('line');
    else if (action === 'tool-polyline') eng.setTool('polyline');
    else if (action === 'tool-rectangle') eng.setTool('rectangle');
    else if (action === 'tool-hatch') eng.setTool('hatch');
    else if (action === 'tool-trim') eng.setTool('trim');
    else if (action === 'select-all') eng.selectAll();
    else if (action === 'zoom-fit') eng.zoomToFit();
    else if (action === 'layer-manager') setShowLayerManager(true);
    else if (action === 'add-comment-here' && contextMenu) {
      setCommentPinModal({ x: contextMenu.worldX, y: contextMenu.worldY, body: '' });
    } else if (action === 'undo') eng.undo();
    else if (action === 'redo') eng.redo();
  };

  const handleSave = async () => {
    const engine = canvasRef.current?.getEngine();
    if (!engine || !canEdit || saving) return;
    setSaving(true);
    try {
      const { layers: nextLayers, entities: nextEntities } = engine.getSceneData();
      const saved = await api.saveDrawingScene(workspaceId, drawingId, {
        expectedVersion: version,
        comment: `Web CAD edit (${nextEntities.length} entities)`,
        layers: nextLayers,
        entities: nextEntities,
      });
      setVersion(saved.version);
      engine.markSaved();
      setDirty(false);
      setConflictBanner(null);
      onNotify(`${t('editor.saved')} v${saved.version}`, 'success');
    } catch (err) {
      if (err instanceof ApiError && err.status === 409) {
        setConflictBanner(t('editor.conflict'));
      }
      onNotify(err instanceof Error ? err.message : 'Save failed', 'error');
    } finally {
      setSaving(false);
    }
  };

  const handleToggleLock = async () => {
    try {
      if (activeLock && activeLock.holderUserId === user.id) {
        await api.releaseLock(workspaceId, drawingId);
        setActiveLock(null);
        onNotify(t('editor.unlock'), 'info');
      } else {
        const lock = await api.acquireLock(workspaceId, drawingId, 600);
        setActiveLock(lock);
        onNotify(t('editor.lock'), 'success');
      }
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Lock operation failed', 'error');
    }
  };

  const handleAddComment = async (body: string, wx?: number | null, wy?: number | null) => {
    if (!body.trim()) return;
    try {
      const created = await api.createComment(workspaceId, drawingId, body.trim(), wx, wy);
      const next = [...comments, created];
      setComments(next);
      setFocusedCommentId(created.id);
      setRightTab('comments');
      syncCommentsToCanvas(next, created.id);
      onNotify('Review comment added', 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to post comment', 'error');
    }
  };

  const handleToggleResolveComment = async (comment: DrawingCommentDto) => {
    try {
      const updated = await api.updateComment(workspaceId, drawingId, comment.id, { isResolved: !comment.isResolved });
      const next = comments.map((c) => (c.id === comment.id ? updated : c));
      setComments(next);
      syncCommentsToCanvas(next, focusedCommentId);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to update comment', 'error');
    }
  };

  const handleDeleteComment = async (commentId: string) => {
    try {
      await api.deleteComment(workspaceId, drawingId, commentId);
      const next = comments.filter((c) => c.id !== commentId);
      setComments(next);
      if (focusedCommentId === commentId) setFocusedCommentId(null);
      syncCommentsToCanvas(next, focusedCommentId === commentId ? null : focusedCommentId);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to delete comment', 'error');
    }
  };

  const openHistory = async () => {
    setShowHistory(true);
    try {
      const list = await api.listRevisions(workspaceId, drawingId);
      setRevisions(list);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load revisions', 'error');
    }
  };

  const handleRestoreRevision = async (revVersion: number) => {
    try {
      const restored = await api.restoreRevision(workspaceId, drawingId, revVersion);
      setShowHistory(false);
      onNotify(`Restored v${revVersion} as v${restored.version}`, 'success');
      await loadDrawing();
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Restore failed', 'error');
    }
  };

  const handleExport = async (fmt: CloudExportFormat) => {
    setShowExport(false);
    try {
      await api.downloadExport(workspaceId, drawingId, fmt, darkTheme);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Export failed', 'error');
    }
  };

  const selectedEntity = useMemo(
    () => (selectedIds.length === 1 ? entities.find((e) => e.id === selectedIds[0]) ?? null : null),
    [entities, selectedIds],
  );

  const selectedMetrics = useMemo(
    () => (selectedEntity ? computeEntityMetrics(selectedEntity) : []),
    [selectedEntity],
  );

  const draftTools: { id: CadTool; icon: React.ReactNode; label: string; editOnly?: boolean }[] = [
    { id: 'select', icon: <MousePointer2 size={15} />, label: t('tool.select') },
    { id: 'line', icon: <Minus size={15} />, label: t('tool.line'), editOnly: true },
    { id: 'polyline', icon: <Spline size={15} />, label: t('tool.polyline'), editOnly: true },
    { id: 'spline', icon: <Activity size={15} />, label: t('tool.spline'), editOnly: true },
    { id: 'rectangle', icon: <Square size={15} />, label: t('tool.rectangle'), editOnly: true },
    { id: 'circle', icon: <Circle size={15} />, label: t('tool.circle'), editOnly: true },
    { id: 'arc', icon: <RotateCcw size={15} />, label: t('tool.arc'), editOnly: true },
    { id: 'ellipse', icon: <MoveDiagonal2 size={15} />, label: t('tool.ellipse'), editOnly: true },
    { id: 'polygon', icon: <Hexagon size={15} />, label: t('tool.polygon'), editOnly: true },
    { id: 'hatch', icon: <Hash size={15} />, label: t('tool.hatch'), editOnly: true },
    { id: 'text', icon: <Type size={15} />, label: t('tool.text'), editOnly: true },
    { id: 'dimension', icon: <PencilRuler size={15} />, label: t('tool.dimension'), editOnly: true },
    { id: 'dimradius', icon: <CircleDot size={15} />, label: t('tool.dimradius'), editOnly: true },
    { id: 'dimdiameter', icon: <Compass size={15} />, label: t('tool.dimdiameter'), editOnly: true },
    { id: 'dimangular', icon: <Gauge size={15} />, label: t('tool.dimangular'), editOnly: true },
  ];

  const modifyTools: { id: CadTool; icon: React.ReactNode; label: string }[] = [
    { id: 'move', icon: <Move size={15} />, label: t('tool.move') },
    { id: 'copy', icon: <CopyIcon size={15} />, label: t('tool.copy') },
    { id: 'rotate', icon: <RotateCw size={15} />, label: t('tool.rotate') },
    { id: 'mirror', icon: <FlipHorizontal2 size={15} />, label: t('tool.mirror') },
    { id: 'offset', icon: <LayersIcon size={15} />, label: t('tool.offset') },
    { id: 'scale', icon: <Expand size={15} />, label: t('tool.scale') },
    { id: 'trim', icon: <Scissors size={15} />, label: t('tool.trim') },
    { id: 'extend', icon: <ArrowUpRight size={15} />, label: t('tool.extend') },
    { id: 'fillet', icon: <CornerUpRight size={15} />, label: t('tool.fillet') },
    { id: 'chamfer', icon: <Slash size={15} />, label: t('tool.chamfer') },
    { id: 'matchprop', icon: <Paintbrush size={15} />, label: t('tool.matchprop') },
  ];

  const updateSelectedNumeric = (field: keyof CadSceneEntityDto, raw: string) => {
    if (!selectedEntity) return;
    const val = Number(raw);
    if (!Number.isFinite(val)) return;
    canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({ ...ent, [field]: val }));
  };

  return (
    <div className="editor-shell" data-testid="editor-view">
      <header className="editor-header">
        <div style={{ display: 'flex', alignItems: 'center', gap: 8, minWidth: 0 }}>
          <button className="btn btn-sm" onClick={onBack} data-testid="editor-back-btn">
            <ArrowLeft size={14} />
            {t('editor.back')}
          </button>
          <strong style={{ fontSize: 14, whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>
            {sceneMeta?.name ?? '...'}
          </strong>
          <span className="pill pill-accent mono" data-testid="editor-version-badge">
            v{version}
          </span>
          {dirty ? (
            <span className="pill pill-warning">{t('editor.unsaved')}</span>
          ) : (
            <span className="pill pill-success">{t('editor.saved')}</span>
          )}
          {!canEdit && <span className="pill pill-danger">{t('editor.readOnly')}</span>}
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
          {collaborators.length > 0 && (
            <span className="pill" title={collaborators.map((c) => c.displayName).join(', ')}>
              <Users size={12} />
              {collaborators.length}
            </span>
          )}

          <button
            className="btn btn-icon"
            disabled={!canEdit || !status?.canUndo}
            onClick={() => canvasRef.current?.getEngine()?.undo()}
            title="Undo (Ctrl+Z)"
          >
            <Undo2 size={15} />
          </button>
          <button
            className="btn btn-icon"
            disabled={!canEdit || !status?.canRedo}
            onClick={() => canvasRef.current?.getEngine()?.redo()}
            title="Redo (Ctrl+Y)"
          >
            <Redo2 size={15} />
          </button>

          {sceneMeta?.canEdit && (
            <button
              className={`btn btn-sm ${activeLock?.holderUserId === user.id ? 'btn-primary' : ''}`}
              disabled={lockedByOther}
              onClick={() => void handleToggleLock()}
              title={activeLock ? `${activeLock.holderDisplayName}` : t('editor.lock')}
            >
              {activeLock ? <Lock size={13} /> : <Unlock size={13} />}
              {activeLock
                ? activeLock.holderUserId === user.id
                  ? t('editor.unlock')
                  : activeLock.holderDisplayName
                : t('editor.lock')}
            </button>
          )}

          <button
            className="btn btn-primary btn-sm"
            disabled={!canEdit || saving}
            onClick={() => void handleSave()}
            data-testid="editor-save-btn"
          >
            <Save size={13} />
            {saving ? t('editor.saving') : t('editor.save')}
          </button>

          <button className="btn btn-sm" onClick={() => void openHistory()}>
            <History size={13} />
            {t('editor.history')}
          </button>

          {sceneMeta?.canEdit && (
            <button className="btn btn-sm" onClick={() => setShowShare(true)} data-testid="editor-share-btn">
              <Share2 size={13} />
              {t('dash.share')}
            </button>
          )}

          <div style={{ position: 'relative' }}>
            <button className="btn btn-sm" onClick={() => setShowExport((v) => !v)}>
              <Download size={13} />
              {t('dash.export')}
            </button>
            {showExport && (
              <div
                style={{
                  position: 'absolute',
                  right: 0,
                  top: 34,
                  background: 'var(--bg-elevated)',
                  border: '1px solid var(--border-strong)',
                  borderRadius: 8,
                  padding: 4,
                  display: 'flex',
                  flexDirection: 'column',
                  zIndex: 40,
                  minWidth: 112,
                  boxShadow: 'var(--shadow)',
                }}
              >
                {(['pdf', 'dxf', 'svg', 'png', 'd2cad'] as CloudExportFormat[]).map((fmt) => (
                  <button
                    key={fmt}
                    className="btn btn-ghost btn-sm"
                    style={{ justifyContent: 'flex-start' }}
                    onClick={() => void handleExport(fmt)}
                  >
                    {fmt.toUpperCase()}
                  </button>
                ))}
              </div>
            )}
          </div>

          <TopUtilities darkTheme={darkTheme} onToggleTheme={onToggleTheme} />
        </div>
      </header>

      {conflictBanner && (
        <div
          style={{
            padding: '7px 14px',
            background: 'rgba(251, 191, 36, 0.16)',
            borderBottom: '1px solid rgba(251, 191, 36, 0.45)',
            color: 'var(--warning)',
            fontSize: 12.5,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
          }}
        >
          <span>{conflictBanner}</span>
          <button className="btn btn-sm" onClick={() => void loadDrawing()}>
            Reload Latest
          </button>
        </div>
      )}

      <div className="editor-body">
        {/* Left Vertical Tool Rail (Draft + Modify + Measure/Comment + View) */}
        <nav className="tool-rail" aria-label="CAD Tools" style={{ overflowY: 'auto' }}>
          {draftTools.map((item) => (
            <button
              key={item.id}
              className={`tool-btn ${tool === item.id ? 'active' : ''}`}
              disabled={Boolean(item.editOnly && !canEdit)}
              onClick={() => canvasRef.current?.getEngine()?.setTool(item.id)}
              title={item.label}
              data-testid={`tool-${item.id}`}
            >
              {item.icon}
            </button>
          ))}

          <div style={{ width: 24, height: 1, background: 'var(--border)', margin: '3px 0', flexShrink: 0 }} />

          {modifyTools.map((item) => (
            <button
              key={item.id}
              className={`tool-btn ${tool === item.id ? 'active' : ''}`}
              disabled={!canEdit}
              onClick={() => canvasRef.current?.getEngine()?.setTool(item.id)}
              title={item.label}
              data-testid={`tool-${item.id}`}
            >
              {item.icon}
            </button>
          ))}
          <button
            className="tool-btn"
            disabled={!canEdit || selectedIds.length === 0}
            onClick={() => setShowArrayModal(true)}
            title={t('tool.array')}
            data-testid="tool-array"
          >
            <Grid size={15} />
          </button>
          <button
            className="tool-btn"
            disabled={!canEdit || selectedIds.length === 0}
            onClick={() => canvasRef.current?.getEngine()?.explodeSelected()}
            title={t('tool.explode')}
            data-testid="tool-explode"
          >
            <Ungroup size={15} />
          </button>
          <button
            className="tool-btn"
            disabled={!canEdit || selectedIds.length < 2}
            onClick={() => canvasRef.current?.getEngine()?.joinSelected()}
            title={t('tool.join')}
            data-testid="tool-join"
          >
            <Link size={15} />
          </button>
          <button
            className="tool-btn"
            onClick={() => {
              const eng = canvasRef.current?.getEngine();
              setBlocks(eng?.listBlocks() ?? []);
              setShowBlockLibrary(true);
            }}
            title={t('tool.blocks')}
            data-testid="tool-blocks"
          >
            <Box size={15} />
          </button>

          <div style={{ width: 24, height: 1, background: 'var(--border)', margin: '3px 0', flexShrink: 0 }} />

          <button
            className={`tool-btn ${tool === 'measure' ? 'active' : ''}`}
            onClick={() => canvasRef.current?.getEngine()?.setTool('measure')}
            title={t('tool.measure')}
            data-testid="tool-measure"
          >
            <Ruler size={15} />
          </button>
          <button
            className={`tool-btn ${tool === 'area' ? 'active' : ''}`}
            onClick={() => canvasRef.current?.getEngine()?.setTool('area')}
            title={t('tool.area')}
            data-testid="tool-area"
          >
            <Pentagon size={15} />
          </button>
          <button
            className={`tool-btn ${tool === 'comment' ? 'active' : ''}`}
            onClick={() => canvasRef.current?.getEngine()?.setTool('comment')}
            title={t('tool.comment')}
            data-testid="tool-comment"
          >
            <MessageSquarePlus size={15} />
          </button>
          <button
            className="tool-btn"
            onClick={() => canvasRef.current?.getEngine()?.zoomToFit()}
            title={t('editor.fit')}
          >
            <Maximize2 size={15} />
          </button>
          <button
            className={`tool-btn ${gridOn ? 'active' : ''}`}
            onClick={() => {
              const next = !gridOn;
              setGridOn(next);
              canvasRef.current?.getEngine()?.setGridVisible(next);
            }}
            title={t('editor.grid')}
          >
            <Grid3X3 size={15} />
          </button>
          <button
            className={`tool-btn ${snapOn ? 'active' : ''}`}
            onClick={() => {
              const next = !snapOn;
              setSnapOn(next);
              canvasRef.current?.getEngine()?.setSnapEnabled(next);
            }}
            title={t('editor.snap')}
          >
            <Magnet size={15} />
          </button>
        </nav>

        {/* Left Sidebar: Layers & Entities */}
        <aside className="editor-side">
          <div className="side-section-header">
            <span style={{ display: 'inline-flex', alignItems: 'center', gap: 5 }}>
              {t('editor.layers')} ({layers.length})
              {status?.isLayerIsolated && (
                <button
                  className="pill pill-warning"
                  style={{ cursor: 'pointer', border: 'none', fontSize: 10, padding: '1px 5px' }}
                  onClick={() => canvasRef.current?.getEngine()?.unisolateLayers()}
                  title={t('layers.unisolate')}
                >
                  ISO ×
                </button>
              )}
            </span>
            <div style={{ display: 'inline-flex', gap: 2 }}>
              <button
                className="btn btn-ghost btn-sm"
                style={{ padding: '2px 5px' }}
                onClick={() => setShowLayerManager(true)}
                title={`${t('layers.managerTitle')} (LA)`}
                data-testid="open-layer-manager-btn"
              >
                <SlidersHorizontal size={12} />
              </button>
              {canEdit && (
                <button
                  className="btn btn-ghost btn-sm"
                  style={{ padding: '2px 5px' }}
                  onClick={() => {
                    const palette = ['#38bdf8', '#f472b6', '#fbbf24', '#a78bfa', '#34d399', '#fb7185'];
                    const created = canvasRef.current
                      ?.getEngine()
                      ?.addLayer(`Layer-${layers.length + 1}`, palette[layers.length % palette.length]);
                    if (created) setActiveLayerId(created.id);
                  }}
                  title={t('editor.addLayer')}
                >
                  <Plus size={13} />
                </button>
              )}
            </div>
          </div>
          <div className="side-scroll" style={{ maxHeight: '42%', borderBottom: '1px solid var(--border)' }}>
            {layers.map((layer) => (
              <div
                key={layer.id}
                className={`layer-row ${activeLayerId === layer.id ? 'active' : ''}`}
                style={{ opacity: layer.isFrozen ? 0.55 : 1 }}
                onClick={() => {
                  setActiveLayerId(layer.id);
                  canvasRef.current?.getEngine()?.setActiveLayer(layer.id);
                }}
              >
                <button
                  className="btn btn-ghost btn-icon"
                  style={{ width: 20, height: 20 }}
                  onClick={(e) => {
                    e.stopPropagation();
                    canvasRef.current?.getEngine()?.updateLayer(layer.id, { isVisible: !layer.isVisible });
                  }}
                >
                  {layer.isVisible ? <Eye size={11} /> : <EyeOff size={11} />}
                </button>
                <button
                  className="btn btn-ghost btn-icon"
                  style={{ width: 20, height: 20 }}
                  disabled={!canEdit}
                  onClick={(e) => {
                    e.stopPropagation();
                    canvasRef.current?.getEngine()?.updateLayer(layer.id, { isFrozen: !layer.isFrozen });
                  }}
                  title={t('layers.colFreeze')}
                >
                  <Snowflake size={11} color={layer.isFrozen ? 'var(--accent)' : undefined} opacity={layer.isFrozen ? 1 : 0.35} />
                </button>
                <input
                  type="color"
                  value={layer.colorHex}
                  disabled={!canEdit}
                  onClick={(e) => e.stopPropagation()}
                  onChange={(e) => canvasRef.current?.getEngine()?.updateLayer(layer.id, { colorHex: e.target.value })}
                  style={{ width: 14, height: 14, border: 'none', padding: 0, background: 'none', cursor: 'pointer' }}
                />
                <span style={{ flex: 1, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap', fontSize: 12 }}>
                  {layer.name}
                </span>
                <button
                  className="btn btn-ghost btn-icon"
                  style={{ width: 20, height: 20 }}
                  disabled={!canEdit}
                  onClick={(e) => {
                    e.stopPropagation();
                    canvasRef.current?.getEngine()?.updateLayer(layer.id, { isLocked: !layer.isLocked });
                  }}
                >
                  {layer.isLocked ? <Lock size={11} color="var(--warning)" /> : <Unlock size={11} opacity={0.35} />}
                </button>
              </div>
            ))}
          </div>

          <div className="side-section-header">
            <span>
              {t('editor.entities')} ({entities.length})
            </span>
          </div>
          <div className="side-scroll">
            {entities.map((ent) => (
              <div
                key={ent.id}
                className={`entity-row ${selectedIds.includes(ent.id) ? 'active' : ''}`}
                onClick={() => {
                  setRightTab('inspector');
                  canvasRef.current?.getEngine()?.selectEntity(ent.id, false);
                }}
                onDoubleClick={() => canvasRef.current?.getEngine()?.selectEntity(ent.id, true)}
              >
                <span className="pill mono" style={{ fontSize: 10, padding: '1px 5px' }}>
                  {ent.kind.slice(0, 4)}
                </span>
                <span style={{ flex: 1, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                  {ent.name || `${ent.kind} #${Math.abs(ent.id)}`}
                </span>
              </div>
            ))}
          </div>
        </aside>

        {/* Center: HTML5 Canvas + Dynamic Input + HUD + Command Log + Command Bar */}
        <div className="canvas-stage" style={{ position: 'relative' }}>
          <div style={{ position: 'relative', flex: 1, minHeight: 0, display: 'flex' }}>
            <CadCanvasView
              ref={canvasRef}
              darkTheme={darkTheme}
              callbacks={{
                onSceneChanged: (nextEnts, nextLayers, isDirty) => {
                  setEntities(nextEnts);
                  setLayers(nextLayers);
                  setDirty(isDirty);
                },
                onSelectionChanged: setSelectedIds,
                onStatusChanged: (st) => {
                  setStatus(st);
                  setDynOn(st.dynamicInputEnabled);
                  setOrthoOn(st.orthoEnabled);
                  setPolarOn(st.polarEnabled);
                  setPolarInc(st.polarIncrementDeg);
                  setSnapOn(st.snapEnabled);
                  setGridOn(st.gridVisible);
                },
                onToolChanged: setTool,
                onCommandMessage: setCommandHint,
                onCommandLog: (entry) => {
                  setCmdLog((prev) => [...prev.slice(-79), { id: Date.now() + Math.random(), ...entry }]);
                },
                onDynamicInputChanged: setDynState,
                onContextMenuRequested: setContextMenu,
                onOpenLayerManager: () => setShowLayerManager(true),
                onOpenArrayModal: () => setShowArrayModal(true),
                onOpenBlockLibrary: () => {
                  setBlocks(canvasRef.current?.getEngine()?.listBlocks() ?? []);
                  setShowBlockLibrary(true);
                },
                onOpenAiPanel: () => setRightTab('ai'),
                onLocalScenePatch: (op, upserted, deleted, nextLayers) => {
                  collabRef.current?.broadcastScenePatch(drawingId, op, upserted, deleted, nextLayers);
                },
                onCursorWorldMoved: (wx, wy, activeTool) => {
                  collabRef.current?.updateCursor(drawingId, wx, wy, activeTool);
                },
                onRequestTextPlacement: (wx, wy) => {
                  setTextModal({ x: wx, y: wy, text: 'Note', height: 10 });
                },
                onRequestCommentPlacement: (wx, wy) => {
                  setCommentPinModal({ x: wx, y: wy, body: '' });
                },
                onCommentPinClicked: (id) => {
                  setFocusedCommentId(id);
                  setRightTab('comments');
                },
              }}
            />

            <DynamicInputOverlay
              state={dynState}
              enabled={dynOn && canEdit}
              onCommit={(p, s) => canvasRef.current?.getEngine()?.commitDynamicInput(p, s)}
              onCancel={() => canvasRef.current?.getEngine()?.cancelActiveAction()}
            />

            {status && (
              <div className="canvas-hud mono" data-testid="canvas-hud">
                <span>
                  X: {status.worldX.toFixed(1)} Y: {status.worldY.toFixed(1)}
                </span>
                <span>·</span>
                <span>{(status.zoom * 100).toFixed(0)}%</span>
                {status.snapKind !== 'none' && (
                  <>
                    <span>·</span>
                    <span style={{ color: '#fbbf24' }}>SNAP:{status.snapKind.toUpperCase()}</span>
                  </>
                )}
                <span>·</span>
                <span data-testid="hud-entity-count">{status.entityCount} entities</span>
                {status.measureSummary && (
                  <>
                    <span>·</span>
                    <span style={{ color: '#fbbf24' }}>{status.measureSummary}</span>
                  </>
                )}
              </div>
            )}
          </div>

          {showCmdLog && (
            <div className="cmd-log-drawer mono" data-testid="cmd-log-drawer">
              {cmdLog.length === 0 ? (
                <div style={{ color: 'var(--text-dim)' }}>Command terminal ready. Type any command (L, PL, REC, C, POL, TR, EX, F, CHA, AR, X, J, LA)...</div>
              ) : (
                cmdLog.map((line) => (
                  <div
                    key={line.id}
                    style={{
                      color:
                        line.kind === 'cmd'
                          ? 'var(--accent)'
                          : line.kind === 'warn'
                            ? 'var(--warning)'
                            : 'var(--text-muted)',
                    }}
                  >
                    {line.text}
                  </div>
                ))
              )}
              <div ref={logEndRef} />
            </div>
          )}

          {suggestions.length > 0 && (
            <div className="cmd-autocomplete" data-testid="cmd-autocomplete">
              {suggestions.map((cmd, idx) => (
                <button
                  key={cmd.id}
                  type="button"
                  className={`cmd-auto-item ${idx === autoIdx ? 'active' : ''}`}
                  onMouseDown={(e) => {
                    e.preventDefault();
                    runCommandText(cmd.name);
                  }}
                  data-testid={`cmd-auto-${cmd.id}`}
                >
                  <span>
                    <strong className="mono" style={{ color: 'var(--accent)', marginRight: 8 }}>
                      {cmd.name}
                    </strong>
                    <span style={{ color: 'var(--text-muted)' }}>
                      {locale === 'zh-CN' ? cmd.zh : locale === 'ja-JP' ? cmd.ja : cmd.en}
                    </span>
                  </span>
                  <span className="ctx-shortcut mono">{cmd.aliases[0]}</span>
                </button>
              ))}
            </div>
          )}

          {showOsnapMenu && (
            <div className="osnap-popover" data-testid="osnap-popover">
              <div style={{ fontWeight: 700, fontSize: 11.5, color: 'var(--text-muted)', marginBottom: 2 }}>
                {t('editor.osnap')}
              </div>
              {(['endpoint', 'midpoint', 'center', 'quadrant', 'intersection', 'perpendicular', 'grid'] as (keyof OsnapConfig)[]).map((k) => (
                <label key={k} style={{ display: 'flex', alignItems: 'center', gap: 8, cursor: 'pointer', textTransform: 'capitalize' }}>
                  <input
                    type="checkbox"
                    checked={osnap[k]}
                    onChange={(e) => {
                      const next = { ...osnap, [k]: e.target.checked };
                      setOsnap(next);
                      canvasRef.current?.getEngine()?.setOsnapConfig(next);
                    }}
                  />
                  <span>{k}</span>
                </label>
              ))}
            </div>
          )}

          <form
            className="command-bar"
            onSubmit={(e) => {
              e.preventDefault();
              if (!commandInput.trim()) return;
              if (suggestions.length > 0 && !/^[0-9@.-]/.test(commandInput.trim())) {
                const exact = suggestions.find(
                  (s) =>
                    s.name === commandInput.trim().toUpperCase() ||
                    s.aliases.includes(commandInput.trim().toUpperCase()),
                );
                runCommandText(exact ? exact.name : suggestions[autoIdx]?.name ?? commandInput);
              } else {
                runCommandText(commandInput);
              }
            }}
          >
            <button
              type="button"
              className="btn btn-ghost btn-icon"
              style={{ width: 24, height: 24 }}
              onClick={() => setShowCmdLog((v) => !v)}
              title={t('editor.cmdLog')}
              data-testid="toggle-cmd-log-btn"
            >
              <Terminal size={14} color={showCmdLog ? 'var(--accent)' : 'var(--text-muted)'} />
            </button>
            <input
              className="mono"
              disabled={!sceneMeta}
              value={commandInput}
              onChange={(e) => setCommandInput(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Escape') {
                  setCommandInput('');
                  setShowOsnapMenu(false);
                  canvasRef.current?.getEngine()?.cancelActiveAction();
                } else if (e.key === 'Tab' && suggestions.length > 0) {
                  e.preventDefault();
                  setCommandInput(suggestions[autoIdx]?.name ?? commandInput);
                } else if (e.key === 'ArrowDown') {
                  if (suggestions.length > 0) {
                    e.preventDefault();
                    setAutoIdx((i) => (i + 1) % suggestions.length);
                  } else if (cmdHistory.length > 0) {
                    e.preventDefault();
                    const nextIdx = Math.max(-1, cmdHistoryIdx - 1);
                    setCmdHistoryIdx(nextIdx);
                    setCommandInput(nextIdx >= 0 ? cmdHistory[nextIdx] : '');
                  }
                } else if (e.key === 'ArrowUp') {
                  if (suggestions.length > 0) {
                    e.preventDefault();
                    setAutoIdx((i) => (i - 1 + suggestions.length) % suggestions.length);
                  } else if (cmdHistory.length > 0) {
                    e.preventDefault();
                    const nextIdx = Math.min(cmdHistory.length - 1, cmdHistoryIdx + 1);
                    setCmdHistoryIdx(nextIdx);
                    setCommandInput(cmdHistory[nextIdx]);
                  }
                }
              }}
              placeholder={t('editor.commandPlaceholder')}
              data-testid="cad-command-input"
            />
            {commandHint && (
              <span
                className="mono"
                style={{ fontSize: 11, color: 'var(--text-muted)', maxWidth: 260, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}
                title={commandHint}
              >
                {commandHint}
              </span>
            )}
            <button
              type="button"
              className={`btn btn-sm ${dynOn ? 'btn-primary' : ''}`}
              onClick={() => {
                const next = !dynOn;
                setDynOn(next);
                canvasRef.current?.getEngine()?.setDynamicInputEnabled(next);
              }}
              title={t('editor.dyn')}
              data-testid="toggle-dyn-btn"
            >
              DYN
            </button>
            <button
              type="button"
              className={`btn btn-sm ${snapOn ? 'btn-primary' : ''}`}
              onClick={() => setShowOsnapMenu((v) => !v)}
              title={t('editor.osnap')}
              data-testid="osnap-menu-btn"
            >
              OSNAP
              <ChevronUp size={11} />
            </button>
            <button
              type="button"
              className={`btn btn-sm ${polarOn ? 'btn-primary' : ''}`}
              onClick={() => {
                const next = !polarOn;
                setPolarOn(next);
                canvasRef.current?.getEngine()?.setPolarEnabled(next);
              }}
              title={t('editor.polar')}
              data-testid="toggle-polar-btn"
            >
              POLAR {polarInc}°
            </button>
            <button
              type="button"
              className={`btn btn-sm ${orthoOn ? 'btn-primary' : ''}`}
              onClick={() => {
                const next = !orthoOn;
                setOrthoOn(next);
                canvasRef.current?.getEngine()?.setOrthoEnabled(next);
              }}
            >
              {t('editor.ortho')}
            </button>
          </form>
        </div>

        {/* Right Panel: Property Inspector, Review Comments & AI CAD Copilot */}
        <aside className="editor-inspector">
          <div className="auth-tabs" style={{ marginBottom: 10, gridTemplateColumns: '1fr auto 1fr' }}>
            <button
              type="button"
              className={`auth-tab ${rightTab === 'inspector' ? 'active' : ''}`}
              style={{ fontSize: 11.5, padding: '6px 4px' }}
              onClick={() => setRightTab('inspector')}
              data-testid="right-tab-inspector"
            >
              {t('editor.inspector')}
            </button>
            <button
              type="button"
              className={`auth-tab ${rightTab === 'comments' ? 'active' : ''}`}
              style={{ fontSize: 11.5, padding: '6px 4px' }}
              onClick={() => setRightTab('comments')}
              data-testid="right-tab-comments"
            >
              <MessageSquare size={11} style={{ marginRight: 3, verticalAlign: -1 }} />
              {comments.length}
            </button>
            <button
              type="button"
              className={`auth-tab ${rightTab === 'ai' ? 'active' : ''}`}
              style={{ fontSize: 11.5, padding: '6px 4px' }}
              onClick={() => setRightTab('ai')}
              data-testid="right-tab-ai"
            >
              <Bot size={11} style={{ marginRight: 3, verticalAlign: -1 }} />
              {t('ai.title')}
            </button>
          </div>

          {rightTab === 'ai' ? (
            <AiCopilotPanel
              workspaceId={workspaceId}
              drawingId={drawingId}
              layers={layers}
              entities={entities}
              selectedEntityIds={selectedIds}
              canEdit={canEdit}
              onApplyMutation={(aLayers, aEnts, uEnts, dIds) => {
                canvasRef.current?.getEngine()?.applyAiSceneMutation(aLayers, aEnts, uEnts, dIds);
              }}
              onAutoFixIssues={(issues) => canvasRef.current?.getEngine()?.applyAuditAutoFix(issues) ?? 0}
              onFocusPoint={(wx, wy) => canvasRef.current?.getEngine()?.focusWorldPoint(wx, wy)}
              onPinIssueAsComment={async (issue: CadAuditIssueDto) => {
                await handleAddComment(
                  `[AI DRC · ${issue.severity.toUpperCase()}] ${issue.title}: ${issue.description}`,
                  issue.worldX ?? 0,
                  issue.worldY ?? 0,
                );
              }}
              onNotify={onNotify}
            />
          ) : rightTab === 'inspector' ? (
            selectedIds.length > 1 ? (
              <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }} data-testid="multi-select-inspector">
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                  <span className="pill pill-accent mono">{selectedIds.length} SELECTED</span>
                  <span style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>{t('editor.multiEdit')}</span>
                </div>

                <div className="field" style={{ marginBottom: 0 }}>
                  <label>Layer</label>
                  <select
                    className="select"
                    disabled={!canEdit}
                    defaultValue=""
                    onChange={(e) => {
                      if (!e.target.value) return;
                      canvasRef.current?.getEngine()?.moveSelectedToLayer(Number(e.target.value));
                    }}
                    data-testid="multi-edit-layer"
                  >
                    <option value="">-- Apply Layer to All --</option>
                    {layers.map((l) => (
                      <option key={l.id} value={l.id}>
                        {l.name}
                      </option>
                    ))}
                  </select>
                </div>

                <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label>{t('editor.lineType')}</label>
                    <select
                      className="select"
                      disabled={!canEdit}
                      defaultValue=""
                      onChange={(e) => {
                        if (!e.target.value) return;
                        const lt = e.target.value as CadLineType;
                        canvasRef.current?.getEngine()?.updateSelectedEntities((ent) => ({ ...ent, lineType: lt }));
                      }}
                    >
                      <option value="">--</option>
                      <option value="continuous">Continuous</option>
                      <option value="dashed">Dashed</option>
                      <option value="center">Center</option>
                      <option value="dotted">Dotted</option>
                    </select>
                  </div>
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label>{t('editor.fillPattern')}</label>
                    <select
                      className="select"
                      disabled={!canEdit}
                      defaultValue=""
                      onChange={(e) => {
                        if (!e.target.value) return;
                        const fp = e.target.value as CadFillPattern;
                        canvasRef.current?.getEngine()?.updateSelectedEntities((ent) => ({ ...ent, fillPattern: fp }));
                      }}
                    >
                      <option value="">--</option>
                      <option value="none">None</option>
                      <option value="solid">Solid</option>
                      <option value="diagonal">Diagonal</option>
                      <option value="cross">Cross</option>
                      <option value="horizontal">Horizontal</option>
                      <option value="vertical">Vertical</option>
                    </select>
                  </div>
                </div>

                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: 12 }}>
                  <span>Batch Color</span>
                  <input
                    type="color"
                    disabled={!canEdit}
                    defaultValue="#38bdf8"
                    onChange={(e) => {
                      const hex = e.target.value;
                      canvasRef.current?.getEngine()?.updateSelectedEntities((ent) => ({
                        ...ent,
                        useLayerColor: false,
                        colorHex: hex,
                      }));
                    }}
                    data-testid="multi-edit-color"
                  />
                </div>

                {canEdit && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 6 }}>
                    <button className="btn btn-sm" onClick={() => canvasRef.current?.getEngine()?.bringSelectedToFront()}>
                      <ArrowUpToLine size={12} />
                      {t('editor.bringFront')}
                    </button>
                    <button className="btn btn-sm" onClick={() => canvasRef.current?.getEngine()?.sendSelectedToBack()}>
                      <ArrowDownToLine size={12} />
                      {t('editor.sendBack')}
                    </button>
                    <button
                      className="btn btn-sm"
                      onClick={() => {
                        setBlocks(canvasRef.current?.getEngine()?.listBlocks() ?? []);
                        setShowBlockLibrary(true);
                      }}
                    >
                      <Box size={12} />
                      {t('blocks.create')}
                    </button>
                    <button className="btn btn-danger btn-sm" onClick={() => canvasRef.current?.getEngine()?.deleteSelected()}>
                      <Trash2 size={12} />
                      Delete ({selectedIds.length})
                    </button>
                  </div>
                )}
              </div>
            ) : !selectedEntity ? (
              <div style={{ fontSize: 12.5, lineHeight: 1.6, color: 'var(--text-muted)' }}>
                <p style={{ marginTop: 0 }}>{t('editor.selectHint')}</p>
                <div className="panel-card" style={{ padding: 12, marginTop: 14 }}>
                  <div style={{ fontSize: 12, display: 'flex', flexDirection: 'column', gap: 6 }}>
                    <div style={{ display: 'flex', justifyContent: 'space-between' }}>
                      <span style={{ color: 'var(--text-dim)' }}>Unit</span>
                      <span className="mono">{sceneMeta?.unit ?? 'Millimeter'}</span>
                    </div>
                    <div style={{ display: 'flex', justifyContent: 'space-between' }}>
                      <span style={{ color: 'var(--text-dim)' }}>{t('editor.entities')}</span>
                      <span className="mono">{entities.length}</span>
                    </div>
                    <div style={{ display: 'flex', justifyContent: 'space-between' }}>
                      <span style={{ color: 'var(--text-dim)' }}>{t('editor.layers')}</span>
                      <span className="mono">{layers.length}</span>
                    </div>
                  </div>
                </div>
              </div>
            ) : (
              <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                  <span className="pill pill-accent mono">{selectedEntity.kind.toUpperCase()}</span>
                  {canEdit && (
                    <button
                      className="btn btn-danger btn-sm"
                      onClick={() => canvasRef.current?.getEngine()?.deleteSelected()}
                    >
                      <Trash2 size={12} />
                    </button>
                  )}
                </div>

                <div className="field" style={{ marginBottom: 0 }}>
                  <label>Layer</label>
                  <select
                    className="select"
                    disabled={!canEdit}
                    value={selectedEntity.layerId}
                    onChange={(e) =>
                      canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                        ...ent,
                        layerId: Number(e.target.value),
                      }))
                    }
                  >
                    {layers.map((l) => (
                      <option key={l.id} value={l.id}>
                        {l.name}
                      </option>
                    ))}
                  </select>
                </div>

                <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label>{t('editor.lineType')}</label>
                    <select
                      className="select"
                      disabled={!canEdit}
                      value={selectedEntity.lineType ?? 'continuous'}
                      onChange={(e) =>
                        canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                          ...ent,
                          lineType: e.target.value as CadLineType,
                        }))
                      }
                      data-testid="inspector-linetype"
                    >
                      <option value="continuous">Continuous</option>
                      <option value="dashed">Dashed</option>
                      <option value="center">Center</option>
                      <option value="dotted">Dotted</option>
                    </select>
                  </div>
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label>{t('editor.lineWeight')}</label>
                    <input
                      className="input mono"
                      type="number"
                      step="0.05"
                      min="0.05"
                      max="5"
                      disabled={!canEdit}
                      value={selectedEntity.lineWeight ?? 0.25}
                      onChange={(e) => updateSelectedNumeric('lineWeight', e.target.value)}
                    />
                  </div>
                </div>

                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: 12.5 }}>
                  <label style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                    <input
                      type="checkbox"
                      disabled={!canEdit}
                      checked={selectedEntity.useLayerColor}
                      onChange={(e) =>
                        canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                          ...ent,
                          useLayerColor: e.target.checked,
                        }))
                      }
                    />
                    Color By Layer
                  </label>
                  <input
                    type="color"
                    disabled={!canEdit || selectedEntity.useLayerColor}
                    value={selectedEntity.colorHex || '#38bdf8'}
                    onChange={(e) =>
                      canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                        ...ent,
                        useLayerColor: false,
                        colorHex: e.target.value,
                      }))
                    }
                  />
                </div>

                {selectedEntity.kind === 'line' && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>X1</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.x1 ?? 0} onChange={(e) => updateSelectedNumeric('x1', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Y1</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.y1 ?? 0} onChange={(e) => updateSelectedNumeric('y1', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>X2</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.x2 ?? 0} onChange={(e) => updateSelectedNumeric('x2', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Y2</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.y2 ?? 0} onChange={(e) => updateSelectedNumeric('y2', e.target.value)} />
                    </div>
                  </div>
                )}

                {selectedEntity.kind === 'circle' && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Center X</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.cx ?? 0} onChange={(e) => updateSelectedNumeric('cx', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Center Y</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.cy ?? 0} onChange={(e) => updateSelectedNumeric('cy', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0, gridColumn: 'span 2' }}>
                      <label>Radius</label>
                      <input className="input mono" type="number" step="1" min="0.1" disabled={!canEdit} value={selectedEntity.radius ?? 10} onChange={(e) => updateSelectedNumeric('radius', e.target.value)} />
                    </div>
                  </div>
                )}

                {selectedEntity.kind === 'arc' && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Center X</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.cx ?? 0} onChange={(e) => updateSelectedNumeric('cx', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Center Y</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.cy ?? 0} onChange={(e) => updateSelectedNumeric('cy', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0, gridColumn: 'span 2' }}>
                      <label>Radius</label>
                      <input className="input mono" type="number" step="1" min="0.1" disabled={!canEdit} value={selectedEntity.radius ?? 10} onChange={(e) => updateSelectedNumeric('radius', e.target.value)} />
                    </div>
                  </div>
                )}

                {selectedEntity.kind === 'ellipse' && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Center X</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.cx ?? 0} onChange={(e) => updateSelectedNumeric('cx', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Center Y</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.cy ?? 0} onChange={(e) => updateSelectedNumeric('cy', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Radius X</label>
                      <input className="input mono" type="number" step="1" min="0.1" disabled={!canEdit} value={selectedEntity.radiusX ?? 10} onChange={(e) => updateSelectedNumeric('radiusX', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Radius Y</label>
                      <input className="input mono" type="number" step="1" min="0.1" disabled={!canEdit} value={selectedEntity.radiusY ?? 10} onChange={(e) => updateSelectedNumeric('radiusY', e.target.value)} />
                    </div>
                  </div>
                )}

                {selectedEntity.kind === 'rectangle' && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>X</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.x ?? 0} onChange={(e) => updateSelectedNumeric('x', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Y</label>
                      <input className="input mono" type="number" step="1" disabled={!canEdit} value={selectedEntity.y ?? 0} onChange={(e) => updateSelectedNumeric('y', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Width</label>
                      <input className="input mono" type="number" step="1" min="0.1" disabled={!canEdit} value={selectedEntity.width ?? 10} onChange={(e) => updateSelectedNumeric('width', e.target.value)} />
                    </div>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>Height</label>
                      <input className="input mono" type="number" step="1" min="0.1" disabled={!canEdit} value={selectedEntity.height ?? 10} onChange={(e) => updateSelectedNumeric('height', e.target.value)} />
                    </div>
                  </div>
                )}

                {(selectedEntity.kind === 'polyline' || selectedEntity.kind === 'spline') && (
                  <label style={{ display: 'flex', alignItems: 'center', gap: 8, fontSize: 12.5 }}>
                    <input
                      type="checkbox"
                      disabled={!canEdit}
                      checked={Boolean(selectedEntity.closed)}
                      onChange={(e) =>
                        canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                          ...ent,
                          closed: e.target.checked,
                        }))
                      }
                    />
                    Closed Contour
                  </label>
                )}

                {(selectedEntity.kind === 'circle' ||
                  selectedEntity.kind === 'rectangle' ||
                  selectedEntity.kind === 'ellipse' ||
                  selectedEntity.kind === 'polyline' ||
                  selectedEntity.kind === 'spline') && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr auto', gap: 8, alignItems: 'end' }}>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>{t('editor.fillPattern')}</label>
                      <select
                        className="select"
                        disabled={!canEdit}
                        value={selectedEntity.fillPattern ?? 'none'}
                        onChange={(e) => {
                          const fp = e.target.value as CadFillPattern;
                          canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                            ...ent,
                            fillPattern: fp,
                            fillOpacity: fp === 'solid' ? 0.24 : 0.45,
                            closed: ent.kind === 'polyline' || ent.kind === 'spline' ? (fp !== 'none' ? true : ent.closed) : ent.closed,
                          }));
                        }}
                        data-testid="inspector-fill-pattern"
                      >
                        <option value="none">None</option>
                        <option value="solid">Solid Fill</option>
                        <option value="diagonal">Diagonal Hatch (45°)</option>
                        <option value="cross">Cross Hatch</option>
                        <option value="horizontal">Horizontal Hatch</option>
                        <option value="vertical">Vertical Hatch</option>
                      </select>
                    </div>
                    <input
                      type="color"
                      disabled={!canEdit || !selectedEntity.fillPattern || selectedEntity.fillPattern === 'none'}
                      value={selectedEntity.fillColorHex || selectedEntity.colorHex || '#38bdf8'}
                      onChange={(e) =>
                        canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                          ...ent,
                          fillColorHex: e.target.value,
                        }))
                      }
                      style={{ height: 32, width: 32, border: 'none', background: 'none', cursor: 'pointer' }}
                    />
                  </div>
                )}

                {canEdit && (
                  <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 6 }}>
                    <button className="btn btn-sm" onClick={() => canvasRef.current?.getEngine()?.bringSelectedToFront()}>
                      <ArrowUpToLine size={12} />
                      {t('editor.bringFront')}
                    </button>
                    <button className="btn btn-sm" onClick={() => canvasRef.current?.getEngine()?.sendSelectedToBack()}>
                      <ArrowDownToLine size={12} />
                      {t('editor.sendBack')}
                    </button>
                  </div>
                )}

                {selectedEntity.kind === 'text' && (
                  <>
                    <div className="field" style={{ marginBottom: 0 }}>
                      <label>{t('editor.textPrompt')}</label>
                      <input
                        className="input"
                        disabled={!canEdit}
                        value={selectedEntity.text ?? ''}
                        onChange={(e) =>
                          canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                            ...ent,
                            text: e.target.value,
                          }))
                        }
                      />
                    </div>
                    <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                      <div className="field" style={{ marginBottom: 0 }}>
                        <label>{t('editor.textHeight')}</label>
                        <input
                          className="input mono"
                          type="number"
                          min="1"
                          disabled={!canEdit}
                          value={selectedEntity.textHeight ?? 10}
                          onChange={(e) => updateSelectedNumeric('textHeight', e.target.value)}
                        />
                      </div>
                      <div className="field" style={{ marginBottom: 0 }}>
                        <label>Rot (°)</label>
                        <input
                          className="input mono"
                          type="number"
                          step="15"
                          disabled={!canEdit}
                          value={Math.round(((selectedEntity.rotation ?? 0) * 180) / Math.PI)}
                          onChange={(e) => {
                            const deg = Number(e.target.value);
                            if (!Number.isFinite(deg)) return;
                            canvasRef.current?.getEngine()?.updateEntity(selectedEntity.id, (ent) => ({
                              ...ent,
                              rotation: (deg * Math.PI) / 180,
                            }));
                          }}
                        />
                      </div>
                    </div>
                  </>
                )}

                {selectedMetrics.length > 0 && (
                  <div className="panel-card" style={{ padding: 10, marginTop: 4, marginBottom: 0 }}>
                    {selectedMetrics.map((m) => (
                      <div key={m.label} style={{ display: 'flex', justifyContent: 'space-between', fontSize: 12, padding: '2px 0' }}>
                        <span style={{ color: 'var(--text-dim)' }}>{m.label}</span>
                        <span className="mono">{m.value}</span>
                      </div>
                    ))}
                  </div>
                )}
              </div>
            )
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 10, height: '100%' }} data-testid="comments-panel">
              <div style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>{t('editor.addComment')}</div>
              <div style={{ display: 'flex', flexDirection: 'column', gap: 8, flex: 1, overflowY: 'auto' }}>
                {comments.map((c, idx) => (
                  <div
                    key={c.id}
                    data-testid="comment-card"
                    style={{
                      border: `1px solid ${focusedCommentId === c.id ? 'var(--accent)' : 'var(--border)'}`,
                      borderRadius: 10,
                      padding: 10,
                      background: 'var(--bg-elevated)',
                      cursor: 'pointer',
                    }}
                    onClick={() => {
                      setFocusedCommentId(c.id);
                      syncCommentsToCanvas(comments, c.id);
                      if (c.worldX !== null && c.worldX !== undefined && c.worldY !== null && c.worldY !== undefined) {
                        canvasRef.current?.getEngine()?.focusWorldPoint(c.worldX, c.worldY);
                      }
                    }}
                  >
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 4 }}>
                      <strong style={{ fontSize: 12 }}>
                        #{idx + 1} {c.authorName}
                      </strong>
                      {c.isResolved && (
                        <span className="pill pill-success" style={{ fontSize: 10 }}>
                          <CheckCircle2 size={10} />
                          Resolved
                        </span>
                      )}
                    </div>
                    <div style={{ fontSize: 12.5, whiteSpace: 'pre-wrap', marginBottom: 6 }}>{c.body}</div>
                    {c.worldX !== null && c.worldX !== undefined && c.worldY !== null && c.worldY !== undefined && (
                      <div className="mono" style={{ fontSize: 10.5, color: 'var(--text-dim)', marginBottom: 6 }}>
                        Pin ({c.worldX.toFixed(1)}, {c.worldY.toFixed(1)})
                      </div>
                    )}
                    <div style={{ display: 'flex', gap: 6 }}>
                      <button
                        className="btn btn-sm"
                        style={{ flex: 1, fontSize: 11 }}
                        onClick={(e) => {
                          e.stopPropagation();
                          void handleToggleResolveComment(c);
                        }}
                        data-testid="comment-toggle-resolve"
                      >
                        {c.isResolved ? t('editor.reopen') : t('editor.resolve')}
                      </button>
                      <button
                        className="btn btn-danger btn-sm"
                        onClick={(e) => {
                          e.stopPropagation();
                          void handleDeleteComment(c.id);
                        }}
                      >
                        <Trash2 size={11} />
                      </button>
                    </div>
                  </div>
                ))}
              </div>

              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  void handleAddComment(newGeneralComment, null, null);
                  setNewGeneralComment('');
                }}
                style={{ display: 'flex', gap: 6 }}
              >
                <input
                  className="input"
                  style={{ fontSize: 12, padding: '7px 9px' }}
                  placeholder="Write review note..."
                  value={newGeneralComment}
                  onChange={(e) => setNewGeneralComment(e.target.value)}
                />
                <button className="btn btn-primary btn-sm" type="submit">
                  Post
                </button>
              </form>
            </div>
          )}
        </aside>
      </div>

      {/* Text placement modal */}
      {textModal && (
        <div className="modal-backdrop" onClick={() => setTextModal(null)}>
          <div className="modal-card" style={{ width: 380 }} onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>{t('editor.textPrompt')}</h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setTextModal(null)}>
                <X size={16} />
              </button>
            </div>
            <form
              onSubmit={(e) => {
                e.preventDefault();
                canvasRef.current?.getEngine()?.placeTextAt(textModal.x, textModal.y, textModal.text, textModal.height);
                setTextModal(null);
              }}
            >
              <div className="field">
                <label>{t('editor.textPrompt')}</label>
                <input
                  className="input"
                  autoFocus
                  required
                  value={textModal.text}
                  onChange={(e) => setTextModal({ ...textModal, text: e.target.value })}
                  data-testid="cad-text-input"
                />
              </div>
              <div className="field">
                <label>{t('editor.textHeight')}</label>
                <input
                  className="input mono"
                  type="number"
                  min={1}
                  value={textModal.height}
                  onChange={(e) => setTextModal({ ...textModal, height: Number(e.target.value) || 10 })}
                />
              </div>
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
                <button className="btn" type="button" onClick={() => setTextModal(null)}>
                  {t('dash.cancel')}
                </button>
                <button className="btn btn-primary" type="submit" data-testid="cad-text-confirm">
                  {t('editor.confirm')}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {/* Pinned review comment modal */}
      {commentPinModal && (
        <div className="modal-backdrop" onClick={() => setCommentPinModal(null)}>
          <div className="modal-card" style={{ width: 400 }} onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>
                {t('editor.comments')} ({commentPinModal.x.toFixed(1)}, {commentPinModal.y.toFixed(1)})
              </h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setCommentPinModal(null)}>
                <X size={16} />
              </button>
            </div>
            <form
              onSubmit={(e) => {
                e.preventDefault();
                void handleAddComment(commentPinModal.body, commentPinModal.x, commentPinModal.y);
                setCommentPinModal(null);
              }}
            >
              <div className="field">
                <label>Review Comment</label>
                <textarea
                  className="input"
                  rows={3}
                  autoFocus
                  required
                  value={commentPinModal.body}
                  onChange={(e) => setCommentPinModal({ ...commentPinModal, body: e.target.value })}
                  placeholder="Check bolt clearance at this corner..."
                  data-testid="comment-pin-input"
                />
              </div>
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
                <button className="btn" type="button" onClick={() => setCommentPinModal(null)}>
                  {t('dash.cancel')}
                </button>
                <button className="btn btn-primary" type="submit" data-testid="comment-pin-confirm">
                  Pin Comment
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {/* Revision History modal */}
      {showHistory && (
        <div className="modal-backdrop" onClick={() => setShowHistory(false)}>
          <div className="modal-card" onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>{t('editor.history')}</h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setShowHistory(false)}>
                <X size={16} />
              </button>
            </div>
            <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
              {revisions.map((rev) => (
                <div
                  key={rev.version}
                  style={{
                    border: '1px solid var(--border)',
                    borderRadius: 10,
                    padding: 12,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    gap: 10,
                  }}
                >
                  <div>
                    <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                      <span className="pill pill-accent mono">v{rev.version}</span>
                      <strong style={{ fontSize: 13 }}>{rev.comment || 'Revision'}</strong>
                    </div>
                    <div style={{ fontSize: 11.5, color: 'var(--text-muted)', marginTop: 4 }}>
                      {rev.createdByName} · {rev.entityCount} entities · {new Date(rev.createdAtUtc).toLocaleString()}
                    </div>
                  </div>
                  {canEdit && rev.version !== version && (
                    <button className="btn btn-sm" onClick={() => void handleRestoreRevision(rev.version)}>
                      {t('editor.restore')}
                    </button>
                  )}
                </div>
              ))}
            </div>
          </div>
        </div>
      )}

      {showShare && sceneMeta && (
        <ShareModal
          workspaceId={workspaceId}
          drawingId={drawingId}
          drawingName={sceneMeta.name}
          onClose={() => setShowShare(false)}
          onNotify={onNotify}
        />
      )}

      {showLayerManager && (
        <LayerManagerModal
          layers={layers}
          entities={entities}
          activeLayerId={activeLayerId}
          selectedCount={selectedIds.length}
          isIsolated={Boolean(status?.isLayerIsolated)}
          canEdit={canEdit}
          onSetActive={(id) => {
            setActiveLayerId(id);
            canvasRef.current?.getEngine()?.setActiveLayer(id);
          }}
          onAddLayer={(name, color, weight) => {
            const created = canvasRef.current?.getEngine()?.addLayer(name, color, weight);
            if (created) setActiveLayerId(created.id);
          }}
          onUpdateLayer={(id, patch) => canvasRef.current?.getEngine()?.updateLayer(id, patch)}
          onRenameLayer={(id, name) => canvasRef.current?.getEngine()?.renameLayer(id, name)}
          onDeleteLayer={(id) => canvasRef.current?.getEngine()?.deleteLayer(id)}
          onIsolateLayer={(id) => canvasRef.current?.getEngine()?.isolateLayer(id)}
          onUnisolate={() => canvasRef.current?.getEngine()?.unisolateLayers()}
          onSelectOnLayer={(id) => canvasRef.current?.getEngine()?.selectEntitiesOnLayer(id)}
          onMoveSelectedToLayer={(id) => canvasRef.current?.getEngine()?.moveSelectedToLayer(id)}
          onClose={() => setShowLayerManager(false)}
        />
      )}

      {showArrayModal && (
        <ArrayModal
          selectedCount={selectedIds.length}
          onApplyRectangular={(r, c, sx, sy) => canvasRef.current?.getEngine()?.applyRectangularArray(r, c, sx, sy)}
          onApplyPolar={(cx, cy, cnt, ang, rot) => canvasRef.current?.getEngine()?.applyPolarArray(cx, cy, cnt, ang, rot)}
          onClose={() => setShowArrayModal(false)}
        />
      )}

      {showBlockLibrary && (
        <BlockLibraryModal
          blocks={blocks}
          selectedCount={selectedIds.length}
          canEdit={canEdit}
          onCreateBlock={(name) => {
            const eng = canvasRef.current?.getEngine();
            const created = eng?.createBlockFromSelection(name);
            if (created) {
              setBlocks(eng?.listBlocks() ?? []);
              onNotify(`Saved block "${created.name}"`, 'success');
            }
          }}
          onInsertBlock={(name, x, y, sc, rot) => {
            const n = canvasRef.current?.getEngine()?.insertBlock(name, x, y, sc, rot) ?? 0;
            if (n > 0) onNotify(`Inserted block "${name}" (${n} entities)`, 'success');
          }}
          onDeleteBlock={(name) => {
            const eng = canvasRef.current?.getEngine();
            eng?.deleteBlock(name);
            setBlocks(eng?.listBlocks() ?? []);
          }}
          onClose={() => setShowBlockLibrary(false)}
        />
      )}

      <CanvasContextMenu
        request={contextMenu}
        canEdit={canEdit}
        canUndo={Boolean(status?.canUndo)}
        canRedo={Boolean(status?.canRedo)}
        hasClipboard={Boolean(status?.hasClipboard)}
        onClose={() => setContextMenu(null)}
        onAction={handleContextAction}
      />
    </div>
  );
};
