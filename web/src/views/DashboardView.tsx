import React, { useEffect, useRef, useState } from 'react';
import {
  Activity,
  Bot,
  Building2,
  Compass,
  Copy,
  Download,
  Edit3,
  FileCode2,
  FolderPlus,
  KeyRound,
  LayoutGrid,
  List,
  Lock,
  LogOut,
  Plus,
  RotateCcw,
  Search,
  Share2,
  Shield,
  Sparkles,
  Trash2,
  Upload,
  UserCog,
  UserPlus,
  Users,
  X,
} from 'lucide-react';
import { api, ApiError } from '../api/client';
import { PlanModal } from '../components/PlanModal';
import { ShareModal } from '../components/ShareModal';
import { TopUtilities } from '../components/TopUtilities';
import { useI18n } from '../i18n/translations';
import type {
  AuditLogEntryDto,
  CloudExportFormat,
  DeletedDrawingSummaryDto,
  DrawingSummaryDto,
  ServerReadinessDto,
  UserProfileDto,
  UserSessionDto,
  WorkspaceAiSettingsDto,
  WorkspaceApiKeyDto,
  WorkspaceDto,
  WorkspaceInvitationDto,
  WorkspaceMemberDto,
  WorkspaceRole,
  WorkspaceUsageDto,
} from '../types/api';

interface DashboardViewProps {
  user: UserProfileDto;
  workspaces: WorkspaceDto[];
  activeWorkspaceId: string;
  darkTheme: boolean;
  onToggleTheme: () => void;
  onSelectWorkspace: (workspaceId: string) => void;
  onWorkspacesChanged: (workspaces: WorkspaceDto[]) => void;
  onUserChanged: (user: UserProfileDto) => void;
  onOpenEditor: (workspaceId: string, drawingId: string) => void;
  onLogout: (revokeAll: boolean) => void;
  onNotify: (msg: string, kind?: 'info' | 'success' | 'error') => void;
}

type DashTab = 'drawings' | 'trash' | 'team' | 'apikeys' | 'ai' | 'audit' | 'account';
type SortMode = 'updated' | 'name' | 'entities';

const AI_PROVIDER_PRESETS: Record<string, { label: string; endpoint: string; model: string }> = {
  builtin: { label: 'Built-in Parametric CAD Engine (Zero-Key)', endpoint: '', model: 'direct2dcad-parametric-v1' },
  gemini: { label: 'Google Gemini (OpenAI-Compatible)', endpoint: 'https://generativelanguage.googleapis.com/v1beta/openai', model: 'gemini-2.5-flash' },
  openai: { label: 'OpenAI (GPT-4o / GPT-4.1)', endpoint: 'https://api.openai.com/v1', model: 'gpt-4o-mini' },
  deepseek: { label: 'DeepSeek', endpoint: 'https://api.deepseek.com/v1', model: 'deepseek-chat' },
  qwen: { label: 'Alibaba Qwen (DashScope)', endpoint: 'https://dashscope.aliyuncs.com/compatible-mode/v1', model: 'qwen-plus' },
  ollama: { label: 'Local Ollama (On-Premise)', endpoint: 'http://127.0.0.1:11434/v1', model: 'qwen2.5:14b' },
  lmstudio: { label: 'Local LM Studio (On-Premise)', endpoint: 'http://127.0.0.1:1234/v1', model: 'local-model' },
};

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

const ThumbnailImage: React.FC<{ workspaceId: string; drawing: DrawingSummaryDto; dark: boolean }> = ({
  workspaceId,
  drawing,
  dark,
}) => {
  const [src, setSrc] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    let createdUrl: string | null = null;
    api
      .fetchThumbnailObjectUrl(workspaceId, drawing.id, drawing.currentVersion, dark)
      .then((url) => {
        if (!active) {
          URL.revokeObjectURL(url);
          return;
        }
        createdUrl = url;
        setSrc(url);
      })
      .catch(() => {
        if (active) setSrc(null);
      });
    return () => {
      active = false;
      if (createdUrl) URL.revokeObjectURL(createdUrl);
    };
  }, [workspaceId, drawing.id, drawing.currentVersion, dark]);

  if (!src) {
    return <FileCode2 size={36} color="var(--text-dim)" />;
  }
  return <img src={src} alt={drawing.name} loading="lazy" />;
};

export const DashboardView: React.FC<DashboardViewProps> = ({
  user,
  workspaces,
  activeWorkspaceId,
  darkTheme,
  onToggleTheme,
  onSelectWorkspace,
  onWorkspacesChanged,
  onUserChanged,
  onOpenEditor,
  onLogout,
  onNotify,
}) => {
  const { t } = useI18n();
  const [tab, setTab] = useState<DashTab>('drawings');
  const [search, setSearch] = useState('');
  const [sortMode, setSortMode] = useState<SortMode>('updated');
  const [viewMode, setViewMode] = useState<'grid' | 'list'>('grid');
  const [drawings, setDrawings] = useState<DrawingSummaryDto[]>([]);
  const [trashDrawings, setTrashDrawings] = useState<DeletedDrawingSummaryDto[]>([]);
  const [aiSettings, setAiSettings] = useState<WorkspaceAiSettingsDto | null>(null);
  const [aiProvider, setAiProvider] = useState('builtin');
  const [aiEndpoint, setAiEndpoint] = useState('');
  const [aiModel, setAiModel] = useState('direct2dcad-parametric-v1');
  const [aiKeyInput, setAiKeyInput] = useState('');
  const [aiBusy, setAiBusy] = useState(false);
  const [usage, setUsage] = useState<WorkspaceUsageDto | null>(null);
  const [members, setMembers] = useState<WorkspaceMemberDto[]>([]);
  const [invitations, setInvitations] = useState<WorkspaceInvitationDto[]>([]);
  const [apiKeys, setApiKeys] = useState<WorkspaceApiKeyDto[]>([]);
  const [newKeyName, setNewKeyName] = useState('');
  const [newKeyRole, setNewKeyRole] = useState<WorkspaceRole>('Editor');
  const [newKeyExpiresDays, setNewKeyExpiresDays] = useState('');
  const [revealedSecretKey, setRevealedSecretKey] = useState<string | null>(null);
  const [auditLogs, setAuditLogs] = useState<AuditLogEntryDto[]>([]);
  const [auditFilter, setAuditFilter] = useState('');
  const [sessions, setSessions] = useState<UserSessionDto[]>([]);
  const [profileName, setProfileName] = useState(user.displayName);
  const [currentPassword, setCurrentPassword] = useState('');
  const [nextPassword, setNextPassword] = useState('');
  const [readiness, setReadiness] = useState<ServerReadinessDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [isDraggingFile, setIsDraggingFile] = useState(false);

  // Modals
  const [showCreateDrawing, setShowCreateDrawing] = useState(false);
  const [newDrawingName, setNewDrawingName] = useState('');
  const [newDrawingDesc, setNewDrawingDesc] = useState('');
  const [renameTarget, setRenameTarget] = useState<{ id: string; name: string; description: string } | null>(null);
  const [showCreateWs, setShowCreateWs] = useState(false);
  const [newWsName, setNewWsName] = useState('');
  const [renameWsValue, setRenameWsValue] = useState<string | null>(null);
  const [shareTarget, setShareTarget] = useState<DrawingSummaryDto | null>(null);
  const [showPlanModal, setShowPlanModal] = useState(false);

  // Team invite form
  const [inviteEmail, setInviteEmail] = useState('');
  const [inviteRole, setInviteRole] = useState<WorkspaceRole>('Editor');
  const [exportMenuId, setExportMenuId] = useState<string | null>(null);

  const fileInputRef = useRef<HTMLInputElement | null>(null);
  const activeWs = workspaces.find((w) => w.id === activeWorkspaceId) ?? workspaces[0];
  const isOwner = activeWs?.role === 'Owner';
  const canEdit = activeWs?.role === 'Owner' || activeWs?.role === 'Editor';

  useEffect(() => {
    setProfileName(user.displayName);
  }, [user.displayName]);

  const refreshWorkspaceData = async (wsId: string) => {
    if (!wsId) return;
    setLoading(true);
    try {
      const [dList, u] = await Promise.all([api.listDrawings(wsId), api.getWorkspaceUsage(wsId)]);
      setDrawings(dList);
      setUsage(u);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load workspace', 'error');
    } finally {
      setLoading(false);
    }
  };

  const refreshTeam = async (wsId: string) => {
    try {
      const mList = await api.listMembers(wsId);
      setMembers(mList);
      if (isOwner) {
        const invList = await api.listInvitations(wsId);
        setInvitations(invList);
      } else {
        setInvitations([]);
      }
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load members', 'error');
    }
  };

  const refreshApiKeys = async (wsId: string) => {
    if (!isOwner) {
      setApiKeys([]);
      return;
    }
    try {
      const list = await api.listApiKeys(wsId);
      setApiKeys(list);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load API keys', 'error');
    }
  };

  const refreshSessions = async () => {
    try {
      const list = await api.listSessions();
      setSessions(list);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load sessions', 'error');
    }
  };

  const refreshAudit = async (wsId: string, action?: string) => {
    try {
      const list = await api.listAuditLogs(wsId, 80, action || undefined);
      setAuditLogs(list);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load audit logs', 'error');
    }
  };

  const refreshTrash = async (wsId: string) => {
    try {
      const list = await api.listTrashDrawings(wsId);
      setTrashDrawings(list);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load recycle bin', 'error');
    }
  };

  const refreshAiSettings = async (wsId: string) => {
    try {
      const cfg = await api.getAiSettings(wsId);
      setAiSettings(cfg);
      setAiProvider(cfg.provider || 'builtin');
      setAiEndpoint(cfg.endpoint || '');
      setAiModel(cfg.model || '');
      setAiKeyInput('');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to load AI settings', 'error');
    }
  };

  useEffect(() => {
    api.getReadiness().then(setReadiness).catch(() => setReadiness(null));
  }, []);

  useEffect(() => {
    if (!activeWs) return;
    void refreshWorkspaceData(activeWs.id);
    if (tab === 'trash') void refreshTrash(activeWs.id);
    if (tab === 'team') void refreshTeam(activeWs.id);
    if (tab === 'apikeys') void refreshApiKeys(activeWs.id);
    if (tab === 'ai') void refreshAiSettings(activeWs.id);
    if (tab === 'audit') void refreshAudit(activeWs.id, auditFilter);
    if (tab === 'account') void refreshSessions();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [activeWs?.id, tab, auditFilter]);

  const handleCreateDrawing = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeWs || !newDrawingName.trim()) return;
    try {
      const created = await api.createDrawing(activeWs.id, newDrawingName.trim(), newDrawingDesc.trim());
      setShowCreateDrawing(false);
      setNewDrawingName('');
      setNewDrawingDesc('');
      onOpenEditor(activeWs.id, created.id);
    } catch (err) {
      onNotify(err instanceof ApiError ? err.message : 'Failed to create drawing', 'error');
    }
  };

  const handleRenameDrawing = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeWs || !renameTarget || !renameTarget.name.trim()) return;
    try {
      const updated = await api.updateDrawing(
        activeWs.id,
        renameTarget.id,
        renameTarget.name.trim(),
        renameTarget.description.trim() || null,
      );
      setDrawings((prev) => prev.map((d) => (d.id === updated.id ? updated : d)));
      setRenameTarget(null);
      onNotify('Drawing updated', 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Rename failed', 'error');
    }
  };

  const handleDuplicateDrawing = async (drawing: DrawingSummaryDto) => {
    if (!activeWs) return;
    try {
      const clone = await api.duplicateDrawing(activeWs.id, drawing.id);
      setDrawings((prev) => [clone, ...prev]);
      const u = await api.getWorkspaceUsage(activeWs.id);
      setUsage(u);
      onNotify(`Duplicated as "${clone.name}"`, 'success');
    } catch (err) {
      onNotify(err instanceof ApiError ? err.message : 'Duplicate failed', 'error');
    }
  };

  const handleImportFiles = async (files: FileList | File[]) => {
    if (!activeWs || !canEdit) return;
    for (const file of Array.from(files)) {
      const lower = file.name.toLowerCase();
      if (!lower.endsWith('.dxf') && !lower.endsWith('.d2cad')) {
        onNotify(`Unsupported file: ${file.name}`, 'error');
        continue;
      }
      try {
        const imported = await api.importDrawingFile(activeWs.id, file);
        onNotify(`Imported "${imported.name}" (${imported.entityCount} entities)`, 'success');
      } catch (err) {
        onNotify(err instanceof ApiError ? err.message : `Failed to import ${file.name}`, 'error');
      }
    }
    await refreshWorkspaceData(activeWs.id);
  };

  const handleDeleteDrawing = async (drawing: DrawingSummaryDto) => {
    if (!activeWs) return;
    if (!window.confirm(t('dash.confirmSoftDelete', { name: drawing.name }))) return;
    try {
      await api.deleteDrawing(activeWs.id, drawing.id);
      setDrawings((prev) => prev.filter((d) => d.id !== drawing.id));
      const u = await api.getWorkspaceUsage(activeWs.id);
      setUsage(u);
      onNotify(`Moved "${drawing.name}" to Recycle Bin`, 'info');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Delete failed', 'error');
    }
  };

  const handleRestoreTrash = async (item: DeletedDrawingSummaryDto) => {
    if (!activeWs) return;
    try {
      const restored = await api.restoreDrawingFromTrash(activeWs.id, item.id);
      setTrashDrawings((prev) => prev.filter((d) => d.id !== item.id));
      setDrawings((prev) => [restored, ...prev]);
      const u = await api.getWorkspaceUsage(activeWs.id);
      setUsage(u);
      onNotify(`Restored "${restored.name}"`, 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Restore failed', 'error');
    }
  };

  const handlePurgeTrash = async (item: DeletedDrawingSummaryDto) => {
    if (!activeWs) return;
    if (!window.confirm(t('trash.confirmPurge', { name: item.name }))) return;
    try {
      await api.permanentlyDeleteDrawing(activeWs.id, item.id);
      setTrashDrawings((prev) => prev.filter((d) => d.id !== item.id));
      onNotify(`Permanently purged "${item.name}"`, 'info');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Purge failed', 'error');
    }
  };

  const handleRenameWorkspace = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeWs || !renameWsValue?.trim()) return;
    try {
      const updated = await api.renameWorkspace(activeWs.id, renameWsValue.trim());
      onWorkspacesChanged(workspaces.map((w) => (w.id === updated.id ? { ...w, name: updated.name } : w)));
      setRenameWsValue(null);
      onNotify(`Workspace renamed to "${updated.name}"`, 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Rename workspace failed', 'error');
    }
  };

  const handleSaveAiSettings = async (clearApiKey = false) => {
    if (!activeWs) return;
    setAiBusy(true);
    try {
      const saved = await api.updateAiSettings(activeWs.id, {
        provider: aiProvider,
        endpoint: aiEndpoint.trim(),
        model: aiModel.trim(),
        apiKey: aiKeyInput.trim() || undefined,
        clearApiKey,
      });
      setAiSettings(saved);
      setAiKeyInput('');
      onNotify('AI settings updated', 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to save AI settings', 'error');
    } finally {
      setAiBusy(false);
    }
  };

  const handleCreateWorkspace = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newWsName.trim()) return;
    try {
      const created = await api.createWorkspace(newWsName.trim());
      const next = [...workspaces, created];
      onWorkspacesChanged(next);
      onSelectWorkspace(created.id);
      setNewWsName('');
      setShowCreateWs(false);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to create workspace', 'error');
    }
  };

  const handleCreateInvite = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeWs || !inviteEmail.trim()) return;
    try {
      const created = await api.createInvitation(activeWs.id, inviteEmail.trim(), inviteRole);
      setInvitations((prev) => [created, ...prev]);
      setInviteEmail('');
      onNotify(t('team.sendInvite'), 'success');
    } catch (err) {
      onNotify(err instanceof ApiError ? err.message : 'Invite failed', 'error');
    }
  };

  const handleCreateApiKey = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeWs || !newKeyName.trim()) return;
    try {
      const exp = newKeyExpiresDays.trim() ? Number(newKeyExpiresDays.trim()) : undefined;
      const created = await api.createApiKey(activeWs.id, {
        name: newKeyName.trim(),
        role: newKeyRole,
        expiresInDays: exp && exp > 0 ? exp : undefined,
      });
      setApiKeys((prev) => [created.key, ...prev]);
      setRevealedSecretKey(created.secretKey);
      setNewKeyName('');
      setNewKeyExpiresDays('');
      onNotify('API Key created', 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to create API key', 'error');
    }
  };

  const handleUpdateProfile = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!profileName.trim()) return;
    try {
      const updated = await api.updateProfile(profileName.trim());
      onUserChanged(updated);
      onNotify('Profile updated', 'success');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Update failed', 'error');
    }
  };

  const handleChangePassword = async (e: React.FormEvent) => {
    e.preventDefault();
    try {
      await api.changePassword(currentPassword, nextPassword, true);
      setCurrentPassword('');
      setNextPassword('');
      onNotify('Password updated; other sessions revoked', 'success');
      await refreshSessions();
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Password change failed', 'error');
    }
  };

  const handleExport = async (drawing: DrawingSummaryDto, format: CloudExportFormat) => {
    if (!activeWs) return;
    setExportMenuId(null);
    try {
      await api.downloadExport(activeWs.id, drawing.id, format, darkTheme);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Export failed', 'error');
    }
  };

  const filteredDrawings = drawings
    .filter((d) => {
      const q = search.trim().toLowerCase();
      if (!q) return true;
      return d.name.toLowerCase().includes(q) || (d.description ?? '').toLowerCase().includes(q);
    })
    .sort((a, b) => {
      if (sortMode === 'name') return a.name.localeCompare(b.name);
      if (sortMode === 'entities') return b.entityCount - a.entityCount;
      return new Date(b.updatedAtUtc).getTime() - new Date(a.updatedAtUtc).getTime();
    });

  return (
    <div className="dash-shell" data-testid="dashboard-view">
      <aside className="dash-sidebar">
        <div className="brand-lockup">
          <div className="brand-mark">
            <Compass size={17} />
          </div>
          <div style={{ minWidth: 0 }}>
            <div style={{ fontSize: 14 }}>{t('brand.name')}</div>
            <div style={{ fontSize: 11, color: 'var(--text-muted)', fontWeight: 500, overflow: 'hidden', textOverflow: 'ellipsis' }}>
              {user.displayName} · {user.email}
            </div>
          </div>
        </div>

        <div>
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 6 }}>
            <span style={{ fontSize: 11, fontWeight: 700, color: 'var(--text-dim)', textTransform: 'uppercase' }}>
              {t('nav.workspaces')}
            </span>
            <button className="btn btn-ghost btn-sm" onClick={() => setShowCreateWs(true)} title={t('nav.newWorkspace')}>
              <FolderPlus size={14} />
            </button>
          </div>
          <div className="ws-list">
            {workspaces.map((ws) => (
              <button
                key={ws.id}
                className={`nav-item ${ws.id === activeWs?.id ? 'active' : ''}`}
                onClick={() => onSelectWorkspace(ws.id)}
              >
                <span style={{ display: 'flex', alignItems: 'center', gap: 7, overflow: 'hidden' }}>
                  <Building2 size={14} />
                  <span style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{ws.name}</span>
                </span>
                <span className="pill">{ws.planTier}</span>
              </button>
            ))}
          </div>
        </div>

        <div style={{ borderTop: '1px solid var(--border)', paddingTop: 10 }}>
          <button className={`nav-item ${tab === 'drawings' ? 'active' : ''}`} onClick={() => setTab('drawings')} data-testid="nav-drawings">
            <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
              <FileCode2 size={15} />
              {t('nav.drawings')}
            </span>
            <span className="mono" style={{ fontSize: 11 }}>
              {drawings.length}
            </span>
          </button>
          <button className={`nav-item ${tab === 'trash' ? 'active' : ''}`} onClick={() => setTab('trash')} data-testid="nav-trash">
            <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
              <Trash2 size={15} />
              {t('nav.trash')}
            </span>
            {trashDrawings.length > 0 && (
              <span className="mono" style={{ fontSize: 11 }}>
                {trashDrawings.length}
              </span>
            )}
          </button>
          <button className={`nav-item ${tab === 'team' ? 'active' : ''}`} onClick={() => setTab('team')} data-testid="nav-team">
            <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
              <Users size={15} />
              {t('nav.team')}
            </span>
          </button>
          {isOwner && (
            <>
              <button className={`nav-item ${tab === 'ai' ? 'active' : ''}`} onClick={() => setTab('ai')} data-testid="nav-ai">
                <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                  <Bot size={15} />
                  {t('nav.aiSettings')}
                </span>
              </button>
              <button className={`nav-item ${tab === 'apikeys' ? 'active' : ''}`} onClick={() => setTab('apikeys')} data-testid="nav-apikeys">
                <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                  <KeyRound size={15} />
                  {t('nav.apiKeys')}
                </span>
              </button>
            </>
          )}
          <button className={`nav-item ${tab === 'audit' ? 'active' : ''}`} onClick={() => setTab('audit')} data-testid="nav-audit">
            <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
              <Shield size={15} />
              {t('nav.audit')}
            </span>
          </button>
          <button className={`nav-item ${tab === 'account' ? 'active' : ''}`} onClick={() => setTab('account')} data-testid="nav-account">
            <span style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
              <UserCog size={15} />
              {t('nav.account')}
            </span>
          </button>
        </div>

        {usage && (
          <div className="quota-box" data-testid="quota-box">
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
              <span className="pill pill-accent">{usage.planTier}</span>
              <button className="btn btn-sm" onClick={() => setShowPlanModal(true)} data-testid="upgrade-plan-btn">
                <Sparkles size={12} />
                {t('nav.upgrade')}
              </button>
            </div>
            <div className="quota-row">
              <div className="quota-row-top">
                <span>{t('quota.drawings')}</span>
                <span className="mono">
                  {usage.drawingCount} / {usage.maxDrawings}
                </span>
              </div>
              <div className="quota-bar">
                <div className="quota-fill" style={{ width: `${Math.min(100, (usage.drawingCount / usage.maxDrawings) * 100)}%` }} />
              </div>
            </div>
            <div className="quota-row">
              <div className="quota-row-top">
                <span>{t('quota.storage')}</span>
                <span className="mono">
                  {formatBytes(usage.storageBytes)} / {formatBytes(usage.maxStorageBytes)}
                </span>
              </div>
              <div className="quota-bar">
                <div className="quota-fill" style={{ width: `${Math.min(100, (usage.storageBytes / usage.maxStorageBytes) * 100)}%` }} />
              </div>
            </div>
            <div className="quota-row">
              <div className="quota-row-top">
                <span>
                  {t('quota.members')} · {t('quota.shares')}
                </span>
                <span className="mono">
                  {usage.memberCount}/{usage.maxMembers} · {usage.activeShareLinkCount}/{usage.maxShareLinks}
                </span>
              </div>
            </div>
          </div>
        )}

        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: 11.5, color: 'var(--text-muted)' }}>
          <span style={{ display: 'inline-flex', alignItems: 'center', gap: 5 }}>
            <Activity size={13} color={readiness?.status === 'ready' ? 'var(--success)' : 'var(--warning)'} />
            {readiness?.status === 'ready' ? t('nav.ready') : t('nav.degraded')}
          </span>
          <button className="btn btn-ghost btn-sm" onClick={() => onLogout(false)} title={t('nav.signOut')} data-testid="logout-btn">
            <LogOut size={13} />
            {t('nav.signOut')}
          </button>
        </div>
      </aside>

      <section
        className="dash-content"
        onDragOver={(e) => {
          e.preventDefault();
          if (tab === 'drawings' && canEdit) setIsDraggingFile(true);
        }}
        onDragLeave={() => setIsDraggingFile(false)}
        onDrop={(e) => {
          e.preventDefault();
          setIsDraggingFile(false);
          if (e.dataTransfer.files.length > 0) void handleImportFiles(e.dataTransfer.files);
        }}
      >
        {isDraggingFile && (
          <div className="drop-overlay">
            <Upload size={34} />
            <div>{t('dash.dropHint')}</div>
          </div>
        )}

        <header className="dash-topbar">
          <div style={{ display: 'flex', alignItems: 'center', gap: 10, flex: 1 }}>
            <h2 style={{ margin: 0, fontSize: 17 }} data-testid="workspace-title">
              {activeWs?.name ?? t('nav.drawings')}
            </h2>
            {isOwner && activeWs && (
              <button
                className="btn btn-ghost btn-icon"
                style={{ width: 26, height: 26 }}
                onClick={() => setRenameWsValue(activeWs.name)}
                title={t('dash.renameWorkspace')}
                data-testid="rename-workspace-btn"
              >
                <Edit3 size={13} />
              </button>
            )}
            {tab === 'drawings' && (
              <>
                <div style={{ position: 'relative', maxWidth: 260, flex: 1 }}>
                  <Search size={14} style={{ position: 'absolute', left: 10, top: 10, color: 'var(--text-dim)' }} />
                  <input
                    className="input"
                    style={{ paddingLeft: 30, paddingTop: 6, paddingBottom: 6, fontSize: 12.5 }}
                    value={search}
                    onChange={(e) => setSearch(e.target.value)}
                    placeholder={t('dash.searchPlaceholder')}
                  />
                </div>
                <select
                  className="select"
                  style={{ width: 132, padding: '6px 8px', fontSize: 12 }}
                  value={sortMode}
                  onChange={(e) => setSortMode(e.target.value as SortMode)}
                >
                  <option value="updated">{t('dash.sortUpdated')}</option>
                  <option value="name">{t('dash.sortName')}</option>
                  <option value="entities">{t('dash.sortEntities')}</option>
                </select>
                <button
                  className="btn btn-icon"
                  onClick={() => setViewMode((v) => (v === 'grid' ? 'list' : 'grid'))}
                  title="Toggle Grid / List"
                >
                  {viewMode === 'grid' ? <List size={14} /> : <LayoutGrid size={14} />}
                </button>
              </>
            )}
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            {tab === 'drawings' && canEdit && (
              <>
                <input
                  ref={fileInputRef}
                  type="file"
                  accept=".dxf,.d2cad"
                  style={{ display: 'none' }}
                  onChange={(e) => {
                    if (e.target.files?.length) void handleImportFiles(e.target.files);
                    e.target.value = '';
                  }}
                />
                <button className="btn" onClick={() => fileInputRef.current?.click()} data-testid="import-drawing-btn">
                  <Upload size={14} />
                  {t('dash.importFile')}
                </button>
                <button className="btn btn-primary" onClick={() => setShowCreateDrawing(true)} data-testid="new-drawing-btn">
                  <Plus size={15} />
                  {t('dash.newDrawing')}
                </button>
              </>
            )}
            <TopUtilities darkTheme={darkTheme} onToggleTheme={onToggleTheme} />
          </div>
        </header>

        <div className="dash-scroll">
          {tab === 'drawings' && (
            <>
              {loading ? (
                <div style={{ color: 'var(--text-muted)' }}>{t('common.loading')}</div>
              ) : filteredDrawings.length === 0 ? (
                <div className="panel-card" style={{ textAlign: 'center', padding: 48 }}>
                  <FileCode2 size={42} color="var(--text-dim)" />
                  <h3 style={{ marginTop: 14, marginBottom: 6 }}>{t('dash.emptyTitle')}</h3>
                  <p style={{ color: 'var(--text-muted)', fontSize: 13.5, maxWidth: 440, margin: '0 auto 18px' }}>
                    {t('dash.emptyDesc')}
                  </p>
                  {canEdit && (
                    <button className="btn btn-primary" onClick={() => setShowCreateDrawing(true)}>
                      <Plus size={15} />
                      {t('dash.newDrawing')}
                    </button>
                  )}
                </div>
              ) : viewMode === 'grid' ? (
                <div className="drawing-grid">
                  {filteredDrawings.map((drawing) => (
                    <article key={drawing.id} className="drawing-card" data-testid="drawing-card">
                      <div className="drawing-thumb" onClick={() => onOpenEditor(activeWs.id, drawing.id)}>
                        <ThumbnailImage workspaceId={activeWs.id} drawing={drawing} dark={darkTheme} />
                        <span className="pill" style={{ position: 'absolute', top: 8, left: 8, background: 'rgba(9,13,20,0.78)' }}>
                          v{drawing.currentVersion}
                        </span>
                        {drawing.activeLock && (
                          <span className="pill pill-warning" style={{ position: 'absolute', top: 8, right: 8 }}>
                            <Lock size={11} />
                            {drawing.activeLock.holderDisplayName}
                          </span>
                        )}
                      </div>
                      <div className="drawing-body">
                        <h3 className="drawing-title">{drawing.name}</h3>
                        <div className="drawing-meta">
                          <span className="mono">
                            {drawing.entityCount} {t('dash.entities')}
                          </span>
                          <span>·</span>
                          <span className="mono">{formatBytes(drawing.sizeBytes)}</span>
                          <span>·</span>
                          <span>{drawing.updatedByName}</span>
                        </div>
                        <div className="drawing-actions">
                          <button
                            className="btn btn-primary btn-sm"
                            style={{ flex: 1 }}
                            onClick={() => onOpenEditor(activeWs.id, drawing.id)}
                            data-testid="open-editor-btn"
                          >
                            {t('dash.openEditor')}
                          </button>
                          {canEdit && (
                            <>
                              <button
                                className="btn btn-sm"
                                onClick={() =>
                                  setRenameTarget({
                                    id: drawing.id,
                                    name: drawing.name,
                                    description: drawing.description ?? '',
                                  })
                                }
                                title={t('dash.rename')}
                                data-testid="card-rename-btn"
                              >
                                <Edit3 size={12} />
                              </button>
                              <button
                                className="btn btn-sm"
                                onClick={() => void handleDuplicateDrawing(drawing)}
                                title={t('dash.duplicate')}
                                data-testid="card-duplicate-btn"
                              >
                                <Copy size={12} />
                              </button>
                              <button className="btn btn-sm" onClick={() => setShareTarget(drawing)} title={t('dash.share')} data-testid="card-share-btn">
                                <Share2 size={12} />
                              </button>
                            </>
                          )}
                          <div style={{ position: 'relative' }}>
                            <button
                              className="btn btn-sm"
                              onClick={() => setExportMenuId(exportMenuId === drawing.id ? null : drawing.id)}
                              title={t('dash.export')}
                            >
                              <Download size={12} />
                            </button>
                            {exportMenuId === drawing.id && (
                              <div
                                style={{
                                  position: 'absolute',
                                  right: 0,
                                  bottom: 34,
                                  background: 'var(--bg-elevated)',
                                  border: '1px solid var(--border-strong)',
                                  borderRadius: 8,
                                  padding: 4,
                                  display: 'flex',
                                  flexDirection: 'column',
                                  zIndex: 20,
                                  minWidth: 110,
                                  boxShadow: 'var(--shadow)',
                                }}
                              >
                                {(['pdf', 'dxf', 'svg', 'png', 'd2cad'] as CloudExportFormat[]).map((fmt) => (
                                  <button
                                    key={fmt}
                                    className="btn btn-ghost btn-sm"
                                    style={{ justifyContent: 'flex-start' }}
                                    onClick={() => void handleExport(drawing, fmt)}
                                  >
                                    {fmt.toUpperCase()}
                                  </button>
                                ))}
                              </div>
                            )}
                          </div>
                          {canEdit && (
                            <button className="btn btn-danger btn-sm" onClick={() => void handleDeleteDrawing(drawing)} title={t('dash.delete')} data-testid="card-delete-btn">
                              <Trash2 size={12} />
                            </button>
                          )}
                        </div>
                      </div>
                    </article>
                  ))}
                </div>
              ) : (
                <div className="panel-card">
                  <table className="data-table">
                    <thead>
                      <tr>
                        <th>Name</th>
                        <th>Version</th>
                        <th>Entities</th>
                        <th>Size</th>
                        <th>Updated By</th>
                        <th />
                      </tr>
                    </thead>
                    <tbody>
                      {filteredDrawings.map((d) => (
                        <tr key={d.id}>
                          <td>
                            <strong>{d.name}</strong>
                          </td>
                          <td className="mono">v{d.currentVersion}</td>
                          <td className="mono">{d.entityCount}</td>
                          <td className="mono">{formatBytes(d.sizeBytes)}</td>
                          <td>{d.updatedByName}</td>
                          <td style={{ textAlign: 'right' }}>
                            <button className="btn btn-primary btn-sm" onClick={() => onOpenEditor(activeWs.id, d.id)}>
                              {t('dash.openEditor')}
                            </button>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </>
          )}

          {tab === 'trash' && activeWs && (
            <div className="panel-card" data-testid="trash-panel">
              <h3 style={{ marginTop: 0, fontSize: 15, display: 'flex', alignItems: 'center', gap: 8 }}>
                <Trash2 size={16} color="var(--warning)" />
                {t('trash.title')}
              </h3>
              <p style={{ fontSize: 12.5, color: 'var(--text-muted)', marginTop: 0 }}>{t('trash.subtitle')}</p>

              {trashDrawings.length === 0 ? (
                <div style={{ color: 'var(--text-dim)', fontSize: 13, padding: '18px 0' }}>{t('trash.empty')}</div>
              ) : (
                <table className="data-table">
                  <thead>
                    <tr>
                      <th>Drawing</th>
                      <th>Entities</th>
                      <th>Deleted By</th>
                      <th>Auto-Purge</th>
                      <th />
                    </tr>
                  </thead>
                  <tbody>
                    {trashDrawings.map((item) => (
                      <tr key={item.id} data-testid="trash-row">
                        <td>
                          <strong>{item.name}</strong>
                          <span className="pill mono" style={{ marginLeft: 8, fontSize: 10.5 }}>
                            v{item.currentVersion}
                          </span>
                        </td>
                        <td className="mono">{item.entityCount}</td>
                        <td>{item.deletedByName}</td>
                        <td className="mono" style={{ fontSize: 11.5 }}>
                          {new Date(item.purgeAtUtc).toLocaleDateString()}
                        </td>
                        <td style={{ textAlign: 'right' }}>
                          {canEdit && (
                            <>
                              <button
                                className="btn btn-primary btn-sm"
                                style={{ marginRight: 6 }}
                                onClick={() => void handleRestoreTrash(item)}
                                data-testid="trash-restore-btn"
                              >
                                <RotateCcw size={12} />
                                {t('trash.restore')}
                              </button>
                              <button
                                className="btn btn-danger btn-sm"
                                onClick={() => void handlePurgeTrash(item)}
                                data-testid="trash-purge-btn"
                              >
                                {t('trash.purge')}
                              </button>
                            </>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          )}

          {tab === 'ai' && activeWs && isOwner && (
            <div className="panel-card" data-testid="ai-settings-panel">
              <h3 style={{ marginTop: 0, fontSize: 15, display: 'flex', alignItems: 'center', gap: 8 }}>
                <Bot size={16} color="var(--accent)" />
                {t('ai.settingsTitle')}
              </h3>
              <p style={{ fontSize: 12.5, color: 'var(--text-muted)', marginTop: 0, lineHeight: 1.55 }}>
                {t('ai.settingsDesc')}
              </p>

              {aiSettings && (
                <div className="quota-box" style={{ marginBottom: 16 }}>
                  <div className="quota-row">
                    <div className="quota-row-top">
                      <span>{t('ai.dailyQuota')}</span>
                      <span className="mono" data-testid="ai-settings-quota">
                        {aiSettings.dailyUsed} / {aiSettings.dailyLimit}
                      </span>
                    </div>
                    <div className="quota-bar">
                      <div
                        className="quota-fill"
                        style={{ width: `${Math.min(100, (aiSettings.dailyUsed / Math.max(1, aiSettings.dailyLimit)) * 100)}%` }}
                      />
                    </div>
                  </div>
                </div>
              )}

              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  void handleSaveAiSettings(false);
                }}
                style={{ maxWidth: 560 }}
              >
                <div className="field">
                  <label>{t('ai.provider')}</label>
                  <select
                    className="select"
                    value={aiProvider}
                    onChange={(e) => {
                      const next = e.target.value;
                      setAiProvider(next);
                      const preset = AI_PROVIDER_PRESETS[next];
                      if (preset) {
                        setAiEndpoint(preset.endpoint);
                        setAiModel(preset.model);
                      }
                    }}
                    data-testid="ai-provider-select"
                  >
                    {Object.entries(AI_PROVIDER_PRESETS).map(([key, info]) => (
                      <option key={key} value={key}>
                        {info.label}
                      </option>
                    ))}
                  </select>
                </div>

                {aiProvider !== 'builtin' && (
                  <>
                    <div className="field">
                      <label>{t('ai.endpoint')}</label>
                      <input
                        className="input mono"
                        value={aiEndpoint}
                        onChange={(e) => setAiEndpoint(e.target.value)}
                        placeholder="https://api.openai.com/v1"
                        data-testid="ai-endpoint-input"
                      />
                    </div>
                    <div className="field">
                      <label>{t('ai.model')}</label>
                      <input
                        className="input mono"
                        value={aiModel}
                        onChange={(e) => setAiModel(e.target.value)}
                        placeholder="gemini-2.5-flash"
                        data-testid="ai-model-input"
                      />
                    </div>
                    <div className="field">
                      <label>
                        {t('ai.apiKey')}
                        {aiSettings?.hasApiKey && aiSettings.maskedApiKey ? ` (${aiSettings.maskedApiKey})` : ''}
                      </label>
                      <input
                        className="input mono"
                        type="password"
                        value={aiKeyInput}
                        onChange={(e) => setAiKeyInput(e.target.value)}
                        placeholder={aiSettings?.hasApiKey ? 'Stored securely (enter new key to replace)' : 'sk-... / AIza...'}
                        data-testid="ai-apikey-input"
                      />
                    </div>
                  </>
                )}

                <div style={{ display: 'flex', gap: 8 }}>
                  <button className="btn btn-primary" type="submit" disabled={aiBusy} data-testid="ai-settings-save-btn">
                    {t('ai.saveSettings')}
                  </button>
                  {aiSettings?.hasApiKey && (
                    <button
                      type="button"
                      className="btn btn-danger"
                      disabled={aiBusy}
                      onClick={() => void handleSaveAiSettings(true)}
                    >
                      {t('ai.clearKey')}
                    </button>
                  )}
                </div>
              </form>
            </div>
          )}

          {tab === 'team' && activeWs && (
            <>
              {isOwner && (
                <div className="panel-card">
                  <h3 style={{ marginTop: 0, fontSize: 15, display: 'flex', alignItems: 'center', gap: 8 }}>
                    <UserPlus size={16} color="var(--accent)" />
                    {t('team.inviteTitle')}
                  </h3>
                  <form onSubmit={handleCreateInvite} style={{ display: 'flex', gap: 10, flexWrap: 'wrap' }}>
                    <input
                      className="input"
                      type="email"
                      required
                      style={{ flex: '1 1 240px' }}
                      placeholder={t('team.inviteEmail')}
                      value={inviteEmail}
                      onChange={(e) => setInviteEmail(e.target.value)}
                      data-testid="invite-email-input"
                    />
                    <select
                      className="select"
                      style={{ width: 140 }}
                      value={inviteRole}
                      onChange={(e) => setInviteRole(e.target.value as WorkspaceRole)}
                    >
                      <option value="Viewer">Viewer</option>
                      <option value="Editor">Editor</option>
                      <option value="Owner">Owner</option>
                    </select>
                    <button className="btn btn-primary" type="submit" data-testid="send-invite-btn">
                      {t('team.sendInvite')}
                    </button>
                  </form>

                  <div style={{ marginTop: 18 }}>
                    <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--text-muted)', marginBottom: 8 }}>
                      {t('team.pendingInvites')} ({invitations.length})
                    </div>
                    {invitations.length === 0 ? (
                      <div style={{ fontSize: 12.5, color: 'var(--text-dim)' }}>{t('team.noInvites')}</div>
                    ) : (
                      <table className="data-table">
                        <thead>
                          <tr>
                            <th>Email</th>
                            <th>{t('team.role')}</th>
                            <th>Link</th>
                            <th />
                          </tr>
                        </thead>
                        <tbody>
                          {invitations.map((inv) => {
                            const url = `${location.origin}/invite/${inv.token}`;
                            return (
                              <tr key={inv.id} data-testid="invitation-row">
                                <td>{inv.email}</td>
                                <td>
                                  <span className="pill">{inv.role}</span>
                                </td>
                                <td className="mono" style={{ fontSize: 11.5 }}>
                                  /invite/{inv.token.slice(0, 10)}...
                                </td>
                                <td style={{ textAlign: 'right' }}>
                                  <button
                                    className="btn btn-sm"
                                    style={{ marginRight: 6 }}
                                    onClick={() => {
                                      navigator.clipboard?.writeText(url).catch(() => {});
                                      onNotify(t('common.copied'), 'success');
                                    }}
                                  >
                                    <Copy size={12} />
                                    {t('team.copyInvite')}
                                  </button>
                                  <button
                                    className="btn btn-danger btn-sm"
                                    onClick={async () => {
                                      await api.revokeInvitation(activeWs.id, inv.id);
                                      setInvitations((p) => p.filter((x) => x.id !== inv.id));
                                    }}
                                  >
                                    {t('team.revoke')}
                                  </button>
                                </td>
                              </tr>
                            );
                          })}
                        </tbody>
                      </table>
                    )}
                  </div>
                </div>
              )}

              <div className="panel-card">
                <h3 style={{ marginTop: 0, fontSize: 15 }}>
                  {t('team.members')} ({members.length})
                </h3>
                <table className="data-table">
                  <thead>
                    <tr>
                      <th>Name</th>
                      <th>Email</th>
                      <th>{t('team.role')}</th>
                      <th />
                    </tr>
                  </thead>
                  <tbody>
                    {members.map((m) => (
                      <tr key={m.userId}>
                        <td>{m.displayName}</td>
                        <td className="mono" style={{ fontSize: 12 }}>
                          {m.email}
                        </td>
                        <td>
                          {isOwner ? (
                            <select
                              className="select"
                              style={{ width: 120, padding: '4px 8px', fontSize: 12 }}
                              value={m.role}
                              onChange={async (e) => {
                                try {
                                  const updated = await api.updateMemberRole(activeWs.id, m.userId, e.target.value as WorkspaceRole);
                                  setMembers((prev) => prev.map((x) => (x.userId === m.userId ? updated : x)));
                                } catch (err) {
                                  onNotify(err instanceof Error ? err.message : 'Role update failed', 'error');
                                }
                              }}
                            >
                              <option value="Viewer">Viewer</option>
                              <option value="Editor">Editor</option>
                              <option value="Owner">Owner</option>
                            </select>
                          ) : (
                            <span className="pill">{m.role}</span>
                          )}
                        </td>
                        <td style={{ textAlign: 'right' }}>
                          {isOwner && m.userId !== user.id && (
                            <button
                              className="btn btn-danger btn-sm"
                              onClick={async () => {
                                try {
                                  await api.removeMember(activeWs.id, m.userId);
                                  setMembers((prev) => prev.filter((x) => x.userId !== m.userId));
                                } catch (err) {
                                  onNotify(err instanceof Error ? err.message : 'Remove failed', 'error');
                                }
                              }}
                            >
                              {t('team.remove')}
                            </button>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </>
          )}

          {tab === 'apikeys' && activeWs && isOwner && (
            <div className="panel-card" data-testid="apikeys-panel">
              <h3 style={{ marginTop: 0, fontSize: 15, display: 'flex', alignItems: 'center', gap: 8 }}>
                <KeyRound size={16} color="var(--accent)" />
                {t('apikeys.title')}
              </h3>

              {revealedSecretKey && (
                <div className="alert-info" style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
                  <div>{t('apikeys.onceWarning')}</div>
                  <div style={{ display: 'flex', gap: 8 }}>
                    <input className="input mono" readOnly value={revealedSecretKey} data-testid="apikey-secret-value" />
                    <button
                      className="btn btn-sm"
                      onClick={() => {
                        navigator.clipboard?.writeText(revealedSecretKey).catch(() => {});
                        onNotify(t('common.copied'), 'success');
                      }}
                    >
                      <Copy size={13} />
                    </button>
                    <button className="btn btn-sm" onClick={() => setRevealedSecretKey(null)}>
                      <X size={13} />
                    </button>
                  </div>
                </div>
              )}

              <form onSubmit={handleCreateApiKey} style={{ display: 'flex', gap: 10, flexWrap: 'wrap', marginBottom: 18 }}>
                <input
                  className="input"
                  required
                  style={{ flex: '1 1 200px' }}
                  placeholder="ERP Export Automation"
                  value={newKeyName}
                  onChange={(e) => setNewKeyName(e.target.value)}
                  data-testid="apikey-name-input"
                />
                <select className="select" style={{ width: 130 }} value={newKeyRole} onChange={(e) => setNewKeyRole(e.target.value as WorkspaceRole)}>
                  <option value="Viewer">Viewer</option>
                  <option value="Editor">Editor</option>
                  <option value="Owner">Owner</option>
                </select>
                <input
                  className="input"
                  type="number"
                  min={1}
                  style={{ width: 130 }}
                  placeholder="Days (opt)"
                  value={newKeyExpiresDays}
                  onChange={(e) => setNewKeyExpiresDays(e.target.value)}
                />
                <button className="btn btn-primary" type="submit" data-testid="apikey-create-btn">
                  {t('apikeys.create')}
                </button>
              </form>

              <table className="data-table">
                <thead>
                  <tr>
                    <th>Name</th>
                    <th>Prefix</th>
                    <th>Role</th>
                    <th>Last Used</th>
                    <th />
                  </tr>
                </thead>
                <tbody>
                  {apiKeys.map((k) => (
                    <tr key={k.id} data-testid="apikey-row">
                      <td>
                        <strong>{k.name}</strong>
                      </td>
                      <td className="mono">{k.keyPrefix}...</td>
                      <td>
                        <span className="pill">{k.role}</span>
                      </td>
                      <td className="mono" style={{ fontSize: 12 }}>
                        {k.lastUsedAtUtc ? new Date(k.lastUsedAtUtc).toLocaleString() : 'Never'}
                      </td>
                      <td style={{ textAlign: 'right' }}>
                        <button
                          className="btn btn-danger btn-sm"
                          onClick={async () => {
                            await api.revokeApiKey(activeWs.id, k.id);
                            setApiKeys((p) => p.filter((x) => x.id !== k.id));
                          }}
                        >
                          {t('team.revoke')}
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          {tab === 'audit' && (
            <div className="panel-card" data-testid="audit-panel">
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 14 }}>
                <h3 style={{ margin: 0, fontSize: 15 }}>{t('audit.title')}</h3>
                <select
                  className="select"
                  style={{ width: 220, padding: '6px 10px', fontSize: 12.5 }}
                  value={auditFilter}
                  onChange={(e) => setAuditFilter(e.target.value)}
                >
                  <option value="">{t('audit.filterAll')}</option>
                  <option value="drawing.created">drawing.created</option>
                  <option value="drawing.saved">drawing.saved</option>
                  <option value="drawing.updated">drawing.updated</option>
                  <option value="drawing.duplicated">drawing.duplicated</option>
                  <option value="drawing.imported">drawing.imported</option>
                  <option value="drawing.deleted">drawing.deleted</option>
                  <option value="comment.created">comment.created</option>
                  <option value="share.created">share.created</option>
                  <option value="apikey.created">apikey.created</option>
                  <option value="invitation.created">invitation.created</option>
                  <option value="workspace.plan_changed">workspace.plan_changed</option>
                </select>
              </div>
              {auditLogs.length === 0 ? (
                <div style={{ color: 'var(--text-muted)', fontSize: 13 }}>{t('audit.empty')}</div>
              ) : (
                <table className="data-table">
                  <thead>
                    <tr>
                      <th>Time</th>
                      <th>Action</th>
                      <th>Actor</th>
                      <th>Summary</th>
                    </tr>
                  </thead>
                  <tbody>
                    {auditLogs.map((entry) => (
                      <tr key={entry.id} data-testid="audit-row">
                        <td className="mono" style={{ fontSize: 11.5, whiteSpace: 'nowrap' }}>
                          {new Date(entry.createdAtUtc).toLocaleString()}
                        </td>
                        <td>
                          <span className="pill pill-accent mono">{entry.action}</span>
                        </td>
                        <td className="mono" style={{ fontSize: 12 }}>
                          {entry.actorEmail}
                        </td>
                        <td>{entry.summary}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          )}

          {tab === 'account' && (
            <div data-testid="account-panel">
              <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(320px, 1fr))', gap: 18 }}>
                <div className="panel-card">
                  <h3 style={{ marginTop: 0, fontSize: 15 }}>{t('account.profileTitle')}</h3>
                  <form onSubmit={handleUpdateProfile}>
                    <div className="field">
                      <label>{t('auth.email')}</label>
                      <input className="input mono" readOnly value={user.email} />
                    </div>
                    <div className="field">
                      <label>{t('auth.displayName')}</label>
                      <input
                        className="input"
                        required
                        value={profileName}
                        onChange={(e) => setProfileName(e.target.value)}
                        data-testid="profile-name-input"
                      />
                    </div>
                    <button className="btn btn-primary" type="submit" data-testid="profile-save-btn">
                      Save Profile
                    </button>
                  </form>
                </div>

                <div className="panel-card">
                  <h3 style={{ marginTop: 0, fontSize: 15 }}>{t('account.passwordTitle')}</h3>
                  <form onSubmit={handleChangePassword}>
                    <div className="field">
                      <label>{t('account.currentPassword')}</label>
                      <input
                        className="input"
                        type="password"
                        required
                        value={currentPassword}
                        onChange={(e) => setCurrentPassword(e.target.value)}
                      />
                    </div>
                    <div className="field">
                      <label>{t('account.newPassword')}</label>
                      <input
                        className="input"
                        type="password"
                        required
                        minLength={6}
                        value={nextPassword}
                        onChange={(e) => setNextPassword(e.target.value)}
                      />
                    </div>
                    <button className="btn btn-primary" type="submit">
                      Update Password
                    </button>
                  </form>
                </div>
              </div>

              <div className="panel-card">
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 12 }}>
                  <h3 style={{ margin: 0, fontSize: 15 }}>
                    {t('account.sessionsTitle')} ({sessions.filter((s) => s.isActive).length})
                  </h3>
                  <button className="btn btn-danger btn-sm" onClick={() => onLogout(true)}>
                    <LogOut size={13} />
                    {t('nav.signOutAll')}
                  </button>
                </div>
                <table className="data-table">
                  <thead>
                    <tr>
                      <th>Created</th>
                      <th>Status</th>
                      <th>IP</th>
                      <th>User Agent</th>
                      <th />
                    </tr>
                  </thead>
                  <tbody>
                    {sessions.map((s) => (
                      <tr key={s.id}>
                        <td className="mono" style={{ fontSize: 11.5 }}>
                          {new Date(s.createdAtUtc).toLocaleString()}
                        </td>
                        <td>
                          <span className={`pill ${s.isActive ? 'pill-success' : ''}`}>{s.isActive ? 'Active' : 'Revoked'}</span>
                        </td>
                        <td className="mono" style={{ fontSize: 12 }}>
                          {s.ipAddress || '-'}
                        </td>
                        <td style={{ fontSize: 11.5, color: 'var(--text-muted)', maxWidth: 260, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                          {s.userAgent || '-'}
                        </td>
                        <td style={{ textAlign: 'right' }}>
                          {s.isActive && (
                            <button
                              className="btn btn-danger btn-sm"
                              onClick={async () => {
                                await api.revokeSession(s.id);
                                await refreshSessions();
                              }}
                            >
                              {t('team.revoke')}
                            </button>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </div>
          )}
        </div>
      </section>

      {showCreateDrawing && (
        <div className="modal-backdrop" onClick={() => setShowCreateDrawing(false)}>
          <div className="modal-card" onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>{t('dash.createDrawingTitle')}</h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setShowCreateDrawing(false)}>
                <X size={16} />
              </button>
            </div>
            <form onSubmit={handleCreateDrawing}>
              <div className="field">
                <label>{t('dash.drawingName')}</label>
                <input
                  className="input"
                  required
                  autoFocus
                  value={newDrawingName}
                  onChange={(e) => setNewDrawingName(e.target.value)}
                  placeholder="FloorPlan-L2"
                  data-testid="new-drawing-name"
                />
              </div>
              <div className="field">
                <label>{t('dash.drawingDesc')}</label>
                <input
                  className="input"
                  value={newDrawingDesc}
                  onChange={(e) => setNewDrawingDesc(e.target.value)}
                  placeholder="Optional revision notes"
                />
              </div>
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
                <button className="btn" type="button" onClick={() => setShowCreateDrawing(false)}>
                  {t('dash.cancel')}
                </button>
                <button className="btn btn-primary" type="submit" data-testid="confirm-create-drawing">
                  {t('dash.create')}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {renameTarget && (
        <div className="modal-backdrop" onClick={() => setRenameTarget(null)}>
          <div className="modal-card" onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>{t('dash.rename')}</h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setRenameTarget(null)}>
                <X size={16} />
              </button>
            </div>
            <form onSubmit={handleRenameDrawing}>
              <div className="field">
                <label>{t('dash.drawingName')}</label>
                <input
                  className="input"
                  required
                  autoFocus
                  value={renameTarget.name}
                  onChange={(e) => setRenameTarget({ ...renameTarget, name: e.target.value })}
                  data-testid="rename-drawing-input"
                />
              </div>
              <div className="field">
                <label>{t('dash.drawingDesc')}</label>
                <input
                  className="input"
                  value={renameTarget.description}
                  onChange={(e) => setRenameTarget({ ...renameTarget, description: e.target.value })}
                />
              </div>
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
                <button className="btn" type="button" onClick={() => setRenameTarget(null)}>
                  {t('dash.cancel')}
                </button>
                <button className="btn btn-primary" type="submit" data-testid="confirm-rename-drawing">
                  Save
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {renameWsValue !== null && (
        <div className="modal-backdrop" onClick={() => setRenameWsValue(null)}>
          <div className="modal-card" onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>{t('dash.renameWorkspace')}</h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setRenameWsValue(null)}>
                <X size={16} />
              </button>
            </div>
            <form onSubmit={handleRenameWorkspace}>
              <div className="field">
                <label>Workspace Name</label>
                <input
                  className="input"
                  required
                  autoFocus
                  value={renameWsValue}
                  onChange={(e) => setRenameWsValue(e.target.value)}
                  data-testid="rename-ws-input"
                />
              </div>
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
                <button className="btn" type="button" onClick={() => setRenameWsValue(null)}>
                  {t('dash.cancel')}
                </button>
                <button className="btn btn-primary" type="submit" data-testid="confirm-rename-ws">
                  Save
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {showCreateWs && (
        <div className="modal-backdrop" onClick={() => setShowCreateWs(false)}>
          <div className="modal-card" onClick={(e) => e.stopPropagation()}>
            <div className="modal-header">
              <h3>{t('nav.newWorkspace')}</h3>
              <button className="btn btn-ghost btn-icon" onClick={() => setShowCreateWs(false)}>
                <X size={16} />
              </button>
            </div>
            <form onSubmit={handleCreateWorkspace}>
              <div className="field">
                <label>Workspace Name</label>
                <input className="input" required autoFocus value={newWsName} onChange={(e) => setNewWsName(e.target.value)} placeholder="Structural Engineering" />
              </div>
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
                <button className="btn" type="button" onClick={() => setShowCreateWs(false)}>
                  {t('dash.cancel')}
                </button>
                <button className="btn btn-primary" type="submit">
                  Create
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {shareTarget && activeWs && (
        <ShareModal
          workspaceId={activeWs.id}
          drawingId={shareTarget.id}
          drawingName={shareTarget.name}
          onClose={() => {
            setShareTarget(null);
            void refreshWorkspaceData(activeWs.id);
          }}
          onNotify={onNotify}
        />
      )}

      {showPlanModal && activeWs && usage && (
        <PlanModal
          workspaceId={activeWs.id}
          usage={usage}
          canManage={isOwner}
          onUpdated={(next) => {
            setUsage(next);
            onWorkspacesChanged(workspaces.map((w) => (w.id === activeWs.id ? { ...w, planTier: next.planTier } : w)));
          }}
          onClose={() => setShowPlanModal(false)}
          onNotify={onNotify}
        />
      )}
    </div>
  );
};
