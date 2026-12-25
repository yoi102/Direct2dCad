import type {
  AuditLogEntryDto,
  AuthResponse,
  BillingEventDto,
  CadAiChatResponse,
  CadAiChatTurnDto,
  CadAuditResponse,
  CadBomResponse,
  CadSceneDocumentDto,
  CadSceneEntityDto,
  CadSceneLayerDto,
  CheckoutSessionDto,
  CloudApiErrorDto,
  CloudExportFormat,
  CreatedWorkspaceApiKeyDto,
  DeletedDrawingSummaryDto,
  DrawingChangedEvent,
  DrawingCommentDto,
  DrawingLockChangedEvent,
  DrawingLockDto,
  DrawingPresenceChangedEvent,
  DrawingRevisionDto,
  DrawingScenePatchEvent,
  DrawingShareLinkDto,
  DrawingSummaryDto,
  ForgotPasswordResponse,
  PublicShareInfoDto,
  SaveCadSceneRequest,
  SaveDrawingResponse,
  ServerCapabilitiesDto,
  ServerReadinessDto,
  UnlockShareResponse,
  UserProfileDto,
  UserSessionDto,
  WorkspaceAiSettingsDto,
  WorkspaceApiKeyDto,
  WorkspaceDto,
  WorkspaceInvitationDto,
  WorkspaceMemberDto,
  WorkspacePlanTier,
  WorkspaceRole,
  WorkspaceUsageDto,
} from '../types/api';

const ACCESS_TOKEN_KEY = 'd2dcad_saas_access_token';
const REFRESH_TOKEN_KEY = 'd2dcad_saas_refresh_token';

export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly currentVersion?: number | null;
  readonly activeLock?: DrawingLockDto | null;

  constructor(status: number, dto: CloudApiErrorDto) {
    super(dto.message || `HTTP ${status}`);
    this.status = status;
    this.code = dto.code || String(status);
    this.currentVersion = dto.currentVersion;
    this.activeLock = dto.activeLock;
  }
}

class CloudSaasClient {
  private accessToken: string | null = localStorage.getItem(ACCESS_TOKEN_KEY);
  private refreshToken: string | null = localStorage.getItem(REFRESH_TOKEN_KEY);
  private refreshInFlight: Promise<AuthResponse | null> | null = null;
  private onSessionExpired: (() => void) | null = null;

  setSessionExpiredHandler(fn: (() => void) | null) {
    this.onSessionExpired = fn;
  }

  getAccessToken(): string | null {
    return this.accessToken;
  }

  hasStoredSession(): boolean {
    return Boolean(this.accessToken || this.refreshToken);
  }

  storeTokens(access: string | null, refresh?: string | null) {
    this.accessToken = access;
    if (access) localStorage.setItem(ACCESS_TOKEN_KEY, access);
    else localStorage.removeItem(ACCESS_TOKEN_KEY);

    if (refresh !== undefined) {
      this.refreshToken = refresh;
      if (refresh) localStorage.setItem(REFRESH_TOKEN_KEY, refresh);
      else localStorage.removeItem(REFRESH_TOKEN_KEY);
    }
  }

  clearTokens() {
    this.storeTokens(null, null);
  }

  private async refreshSessionSingleFlight(): Promise<AuthResponse | null> {
    if (!this.refreshToken) return null;
    if (this.refreshInFlight) return this.refreshInFlight;

    this.refreshInFlight = (async () => {
      try {
        const res = await fetch('/api/v1/auth/refresh', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ refreshToken: this.refreshToken }),
        });
        if (!res.ok) {
          this.clearTokens();
          this.onSessionExpired?.();
          return null;
        }
        const data = (await res.json()) as AuthResponse;
        this.storeTokens(data.accessToken, data.refreshToken ?? this.refreshToken);
        return data;
      } catch {
        return null;
      } finally {
        this.refreshInFlight = null;
      }
    })();

    return this.refreshInFlight;
  }

  private async requestRaw(
    path: string,
    init: RequestInit = {},
    allowRefresh = true,
    extraHeaders?: Record<string, string>,
  ): Promise<Response> {
    const headers = new Headers(init.headers);
    if (this.accessToken && !headers.has('Authorization')) {
      headers.set('Authorization', `Bearer ${this.accessToken}`);
    }
    if (extraHeaders) {
      for (const [k, v] of Object.entries(extraHeaders)) headers.set(k, v);
    }

    let response = await fetch(path, { ...init, headers });

    if (response.status === 401 && allowRefresh && this.refreshToken && !path.includes('/auth/')) {
      const refreshed = await this.refreshSessionSingleFlight();
      if (refreshed?.accessToken) {
        headers.set('Authorization', `Bearer ${refreshed.accessToken}`);
        response = await fetch(path, { ...init, headers });
      }
    }

    if (!response.ok) {
      let dto: CloudApiErrorDto = { code: String(response.status), message: response.statusText };
      try {
        const parsed = (await response.json()) as Partial<CloudApiErrorDto>;
        if (parsed && typeof parsed === 'object') {
          dto = {
            code: parsed.code ?? String(response.status),
            message: parsed.message ?? response.statusText,
            currentVersion: parsed.currentVersion,
            activeLock: parsed.activeLock,
          };
        }
      } catch {
        // Non-JSON error body
      }
      throw new ApiError(response.status, dto);
    }
    return response;
  }

  private async requestJson<T>(
    path: string,
    init: RequestInit = {},
    allowRefresh = true,
    extraHeaders?: Record<string, string>,
  ): Promise<T> {
    const headers = new Headers(init.headers);
    if (init.body && typeof init.body === 'string' && !headers.has('Content-Type')) {
      headers.set('Content-Type', 'application/json');
    }
    const response = await this.requestRaw(path, { ...init, headers }, allowRefresh, extraHeaders);
    if (response.status === 204) return undefined as T;
    return (await response.json()) as T;
  }

  // --- Health & Auth ---
  getCapabilities(): Promise<ServerCapabilitiesDto> {
    return this.requestJson<ServerCapabilitiesDto>('/api/v1/capabilities', {}, false);
  }

  getReadiness(): Promise<ServerReadinessDto> {
    return this.requestJson<ServerReadinessDto>('/readyz', {}, false);
  }

  forgotPassword(email: string): Promise<ForgotPasswordResponse> {
    return this.requestJson<ForgotPasswordResponse>(
      '/api/v1/auth/forgot-password',
      { method: 'POST', body: JSON.stringify({ email }) },
      false,
    );
  }

  async resetPassword(token: string, newPassword: string): Promise<void> {
    await this.requestRaw(
      '/api/v1/auth/reset-password',
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ token, newPassword }),
      },
      false,
    );
  }

  listTrashDrawings(workspaceId: string): Promise<DeletedDrawingSummaryDto[]> {
    return this.requestJson<DeletedDrawingSummaryDto[]>(`/api/v1/workspaces/${workspaceId}/drawings/trash`);
  }

  restoreDrawingFromTrash(workspaceId: string, drawingId: string): Promise<DrawingSummaryDto> {
    return this.requestJson<DrawingSummaryDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/restore-trash`, {
      method: 'POST',
    });
  }

  async permanentlyDeleteDrawing(workspaceId: string, drawingId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/permanent`, { method: 'DELETE' });
  }

  createCheckoutSession(workspaceId: string, targetPlan: WorkspacePlanTier): Promise<CheckoutSessionDto> {
    return this.requestJson<CheckoutSessionDto>(`/api/v1/workspaces/${workspaceId}/billing/checkout`, {
      method: 'POST',
      body: JSON.stringify({ targetPlan }),
    });
  }

  listBillingEvents(workspaceId: string): Promise<BillingEventDto[]> {
    return this.requestJson<BillingEventDto[]>(`/api/v1/workspaces/${workspaceId}/billing/events`);
  }

  getAiSettings(workspaceId: string): Promise<WorkspaceAiSettingsDto> {
    return this.requestJson<WorkspaceAiSettingsDto>(`/api/v1/workspaces/${workspaceId}/ai/settings`);
  }

  updateAiSettings(
    workspaceId: string,
    payload: { provider: string; endpoint?: string; model?: string; apiKey?: string; clearApiKey?: boolean },
  ): Promise<WorkspaceAiSettingsDto> {
    return this.requestJson<WorkspaceAiSettingsDto>(`/api/v1/workspaces/${workspaceId}/ai/settings`, {
      method: 'PUT',
      body: JSON.stringify(payload),
    });
  }

  sendAiChat(
    workspaceId: string,
    drawingId: string,
    payload: {
      prompt: string;
      layers: CadSceneLayerDto[];
      entities: CadSceneEntityDto[];
      selectedEntityIds?: number[];
      history?: CadAiChatTurnDto[];
      sketchImageDataUrl?: string | null;
    },
  ): Promise<CadAiChatResponse> {
    return this.requestJson<CadAiChatResponse>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/ai/chat`, {
      method: 'POST',
      body: JSON.stringify(payload),
    });
  }

  runAiAudit(
    workspaceId: string,
    drawingId: string,
    layers: CadSceneLayerDto[],
    entities: CadSceneEntityDto[],
  ): Promise<CadAuditResponse> {
    return this.requestJson<CadAuditResponse>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/ai/audit`, {
      method: 'POST',
      body: JSON.stringify({ layers, entities }),
    });
  }

  computeAiBom(
    workspaceId: string,
    drawingId: string,
    layers: CadSceneLayerDto[],
    entities: CadSceneEntityDto[],
  ): Promise<CadBomResponse> {
    return this.requestJson<CadBomResponse>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/ai/bom`, {
      method: 'POST',
      body: JSON.stringify({ layers, entities }),
    });
  }

  updateProfile(displayName: string): Promise<UserProfileDto> {
    return this.requestJson<UserProfileDto>('/api/v1/auth/profile', {
      method: 'PATCH',
      body: JSON.stringify({ displayName }),
    });
  }

  async changePassword(currentPassword: string, newPassword: string, revokeOtherSessions = true): Promise<void> {
    await this.requestRaw('/api/v1/auth/change-password', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ currentPassword, newPassword, revokeOtherSessions }),
    });
  }

  listSessions(): Promise<UserSessionDto[]> {
    return this.requestJson<UserSessionDto[]>('/api/v1/auth/sessions');
  }

  async revokeSession(sessionId: string): Promise<void> {
    await this.requestRaw(`/api/v1/auth/sessions/${sessionId}`, { method: 'DELETE' });
  }

  renameWorkspace(workspaceId: string, name: string): Promise<WorkspaceDto> {
    return this.requestJson<WorkspaceDto>(`/api/v1/workspaces/${workspaceId}`, {
      method: 'PATCH',
      body: JSON.stringify({ name }),
    });
  }

  listApiKeys(workspaceId: string): Promise<WorkspaceApiKeyDto[]> {
    return this.requestJson<WorkspaceApiKeyDto[]>(`/api/v1/workspaces/${workspaceId}/api-keys`);
  }

  createApiKey(
    workspaceId: string,
    payload: { name: string; role: WorkspaceRole; expiresInDays?: number },
  ): Promise<CreatedWorkspaceApiKeyDto> {
    return this.requestJson<CreatedWorkspaceApiKeyDto>(`/api/v1/workspaces/${workspaceId}/api-keys`, {
      method: 'POST',
      body: JSON.stringify(payload),
    });
  }

  async revokeApiKey(workspaceId: string, keyId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/api-keys/${keyId}`, { method: 'DELETE' });
  }

  updateDrawing(workspaceId: string, drawingId: string, name: string, description?: string | null): Promise<DrawingSummaryDto> {
    return this.requestJson<DrawingSummaryDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}`, {
      method: 'PATCH',
      body: JSON.stringify({ name, description: description ?? null }),
    });
  }

  duplicateDrawing(workspaceId: string, drawingId: string, name?: string): Promise<DrawingSummaryDto> {
    return this.requestJson<DrawingSummaryDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/duplicate`, {
      method: 'POST',
      body: JSON.stringify({ name: name ?? null }),
    });
  }

  listComments(workspaceId: string, drawingId: string): Promise<DrawingCommentDto[]> {
    return this.requestJson<DrawingCommentDto[]>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/comments`);
  }

  createComment(
    workspaceId: string,
    drawingId: string,
    body: string,
    worldX?: number | null,
    worldY?: number | null,
  ): Promise<DrawingCommentDto> {
    return this.requestJson<DrawingCommentDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/comments`, {
      method: 'POST',
      body: JSON.stringify({ body, worldX: worldX ?? null, worldY: worldY ?? null }),
    });
  }

  updateComment(
    workspaceId: string,
    drawingId: string,
    commentId: string,
    patch: { body?: string; isResolved?: boolean },
  ): Promise<DrawingCommentDto> {
    return this.requestJson<DrawingCommentDto>(
      `/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/comments/${commentId}`,
      { method: 'PATCH', body: JSON.stringify(patch) },
    );
  }

  async deleteComment(workspaceId: string, drawingId: string, commentId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/comments/${commentId}`, {
      method: 'DELETE',
    });
  }

  getPublicShareComments(token: string, shareAccessToken?: string | null): Promise<DrawingCommentDto[]> {
    const headers: Record<string, string> = {};
    if (shareAccessToken) headers['X-Share-Token'] = shareAccessToken;
    return this.requestJson<DrawingCommentDto[]>(
      `/api/v1/shares/${encodeURIComponent(token)}/comments`,
      {},
      false,
      headers,
    );
  }

  async register(email: string, displayName: string, password: string): Promise<AuthResponse> {
    const data = await this.requestJson<AuthResponse>(
      '/api/v1/auth/register',
      { method: 'POST', body: JSON.stringify({ email, displayName, password }) },
      false,
    );
    this.storeTokens(data.accessToken, data.refreshToken ?? null);
    return data;
  }

  async login(email: string, password: string): Promise<AuthResponse> {
    const data = await this.requestJson<AuthResponse>(
      '/api/v1/auth/login',
      { method: 'POST', body: JSON.stringify({ email, password }) },
      false,
    );
    this.storeTokens(data.accessToken, data.refreshToken ?? null);
    return data;
  }

  async getMe(): Promise<AuthResponse> {
    const data = await this.requestJson<AuthResponse>('/api/v1/auth/me');
    this.storeTokens(data.accessToken);
    return data;
  }

  async logout(revokeAll = false): Promise<void> {
    try {
      await this.requestRaw(
        '/api/v1/auth/logout',
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ refreshToken: this.refreshToken, revokeAll }),
        },
        false,
      );
    } catch {
      // Best-effort server logout
    } finally {
      this.clearTokens();
    }
  }

  // --- Workspaces, Usage, Plans, Members, Invites, Audit ---
  listWorkspaces(): Promise<WorkspaceDto[]> {
    return this.requestJson<WorkspaceDto[]>('/api/v1/workspaces');
  }

  createWorkspace(name: string): Promise<WorkspaceDto> {
    return this.requestJson<WorkspaceDto>('/api/v1/workspaces', {
      method: 'POST',
      body: JSON.stringify({ name }),
    });
  }

  getWorkspaceUsage(workspaceId: string): Promise<WorkspaceUsageDto> {
    return this.requestJson<WorkspaceUsageDto>(`/api/v1/workspaces/${workspaceId}/usage`);
  }

  updateWorkspacePlan(workspaceId: string, planTier: WorkspacePlanTier): Promise<WorkspaceUsageDto> {
    return this.requestJson<WorkspaceUsageDto>(`/api/v1/workspaces/${workspaceId}/plan`, {
      method: 'PATCH',
      body: JSON.stringify({ planTier }),
    });
  }

  listMembers(workspaceId: string): Promise<WorkspaceMemberDto[]> {
    return this.requestJson<WorkspaceMemberDto[]>(`/api/v1/workspaces/${workspaceId}/members`);
  }

  updateMemberRole(workspaceId: string, userId: string, role: WorkspaceRole): Promise<WorkspaceMemberDto> {
    return this.requestJson<WorkspaceMemberDto>(`/api/v1/workspaces/${workspaceId}/members/${userId}`, {
      method: 'PATCH',
      body: JSON.stringify({ role }),
    });
  }

  async removeMember(workspaceId: string, userId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/members/${userId}`, { method: 'DELETE' });
  }

  createInvitation(workspaceId: string, email: string, role: WorkspaceRole): Promise<WorkspaceInvitationDto> {
    return this.requestJson<WorkspaceInvitationDto>(`/api/v1/workspaces/${workspaceId}/invitations`, {
      method: 'POST',
      body: JSON.stringify({ email, role, expiresInHours: 168 }),
    });
  }

  listInvitations(workspaceId: string): Promise<WorkspaceInvitationDto[]> {
    return this.requestJson<WorkspaceInvitationDto[]>(`/api/v1/workspaces/${workspaceId}/invitations`);
  }

  async revokeInvitation(workspaceId: string, invitationId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/invitations/${invitationId}`, { method: 'DELETE' });
  }

  acceptInvitation(token: string): Promise<WorkspaceDto> {
    return this.requestJson<WorkspaceDto>(`/api/v1/invitations/${encodeURIComponent(token)}/accept`, {
      method: 'POST',
    });
  }

  listAuditLogs(workspaceId: string, limit = 80, action?: string): Promise<AuditLogEntryDto[]> {
    const q = new URLSearchParams({ limit: String(limit) });
    if (action) q.set('action', action);
    return this.requestJson<AuditLogEntryDto[]>(`/api/v1/workspaces/${workspaceId}/audit-logs?${q}`);
  }

  // --- Drawings, Scene Bridge, Locks, Revisions, Exports, Thumbnails ---
  listDrawings(workspaceId: string): Promise<DrawingSummaryDto[]> {
    return this.requestJson<DrawingSummaryDto[]>(`/api/v1/workspaces/${workspaceId}/drawings`);
  }

  getDrawing(workspaceId: string, drawingId: string): Promise<DrawingSummaryDto> {
    return this.requestJson<DrawingSummaryDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}`);
  }

  createDrawing(workspaceId: string, name: string, description?: string): Promise<DrawingSummaryDto> {
    return this.requestJson<DrawingSummaryDto>(`/api/v1/workspaces/${workspaceId}/drawings`, {
      method: 'POST',
      body: JSON.stringify({ name, description: description || null }),
    });
  }

  async importDrawingFile(workspaceId: string, file: File): Promise<DrawingSummaryDto> {
    const ext = file.name.toLowerCase();
    const stem = file.name.replace(/\.[^.]+$/, '') || 'Imported Drawing';
    const isDxf = ext.endsWith('.dxf');
    const endpoint = isDxf
      ? `/api/v1/workspaces/${workspaceId}/drawings/import-dxf?name=${encodeURIComponent(stem)}&unit=Millimeter`
      : `/api/v1/workspaces/${workspaceId}/drawings/import-d2cad?name=${encodeURIComponent(stem)}`;
    const buf = await file.arrayBuffer();
    const response = await this.requestRaw(endpoint, {
      method: 'POST',
      headers: { 'Content-Type': isDxf ? 'application/dxf' : 'application/octet-stream' },
      body: buf,
    });
    return (await response.json()) as DrawingSummaryDto;
  }

  async deleteDrawing(workspaceId: string, drawingId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}`, { method: 'DELETE' });
  }

  getDrawingScene(workspaceId: string, drawingId: string, version?: number): Promise<CadSceneDocumentDto> {
    const q = version ? `?version=${version}` : '';
    return this.requestJson<CadSceneDocumentDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/scene${q}`);
  }

  saveDrawingScene(workspaceId: string, drawingId: string, payload: SaveCadSceneRequest): Promise<SaveDrawingResponse> {
    return this.requestJson<SaveDrawingResponse>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/scene`, {
      method: 'PUT',
      body: JSON.stringify(payload),
    });
  }

  listRevisions(workspaceId: string, drawingId: string): Promise<DrawingRevisionDto[]> {
    return this.requestJson<DrawingRevisionDto[]>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/revisions`);
  }

  restoreRevision(workspaceId: string, drawingId: string, version: number): Promise<SaveDrawingResponse> {
    return this.requestJson<SaveDrawingResponse>(
      `/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/revisions/${version}/restore`,
      { method: 'POST', body: JSON.stringify({ comment: `Restored from v${version}` }) },
    );
  }

  acquireLock(workspaceId: string, drawingId: string, ttlSeconds = 300): Promise<DrawingLockDto> {
    return this.requestJson<DrawingLockDto>(
      `/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/lock?ttlSeconds=${ttlSeconds}`,
      { method: 'POST' },
    );
  }

  async releaseLock(workspaceId: string, drawingId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/lock`, { method: 'DELETE' });
  }

  async fetchThumbnailObjectUrl(workspaceId: string, drawingId: string, version: number, dark: boolean): Promise<string> {
    const theme = dark ? 'dark' : 'light';
    const response = await this.requestRaw(
      `/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/thumbnail?v=${version}&width=480&height=300&theme=${theme}`,
    );
    const blob = await response.blob();
    return URL.createObjectURL(blob);
  }

  async downloadExport(workspaceId: string, drawingId: string, format: CloudExportFormat, dark: boolean): Promise<void> {
    const response = await this.requestRaw(
      `/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/export/${format}?theme=${dark ? 'dark' : 'light'}`,
    );
    await triggerDownload(response, `drawing.${format}`);
  }

  // --- Share Links & Public Anonymous Viewer ---
  createShareLink(
    workspaceId: string,
    drawingId: string,
    payload: { label?: string; password?: string; expiresInHours?: number; allowExport: boolean },
  ): Promise<DrawingShareLinkDto> {
    return this.requestJson<DrawingShareLinkDto>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/shares`, {
      method: 'POST',
      body: JSON.stringify(payload),
    });
  }

  listShareLinks(workspaceId: string, drawingId: string): Promise<DrawingShareLinkDto[]> {
    return this.requestJson<DrawingShareLinkDto[]>(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/shares`);
  }

  async revokeShareLink(workspaceId: string, drawingId: string, shareId: string): Promise<void> {
    await this.requestRaw(`/api/v1/workspaces/${workspaceId}/drawings/${drawingId}/shares/${shareId}`, {
      method: 'DELETE',
    });
  }

  getPublicShareInfo(token: string): Promise<PublicShareInfoDto> {
    return this.requestJson<PublicShareInfoDto>(`/api/v1/shares/${encodeURIComponent(token)}`, {}, false);
  }

  unlockPublicShare(token: string, password: string): Promise<UnlockShareResponse> {
    return this.requestJson<UnlockShareResponse>(
      `/api/v1/shares/${encodeURIComponent(token)}/unlock`,
      { method: 'POST', body: JSON.stringify({ password }) },
      false,
    );
  }

  getPublicShareScene(token: string, shareAccessToken?: string | null): Promise<CadSceneDocumentDto> {
    const headers: Record<string, string> = {};
    if (shareAccessToken) headers['X-Share-Token'] = shareAccessToken;
    return this.requestJson<CadSceneDocumentDto>(`/api/v1/shares/${encodeURIComponent(token)}/scene`, {}, false, headers);
  }

  async downloadPublicExport(
    token: string,
    format: CloudExportFormat,
    shareAccessToken?: string | null,
  ): Promise<void> {
    const headers: Record<string, string> = {};
    if (shareAccessToken) headers['X-Share-Token'] = shareAccessToken;
    const response = await this.requestRaw(
      `/api/v1/shares/${encodeURIComponent(token)}/export/${format}`,
      {},
      false,
      headers,
    );
    await triggerDownload(response, `shared-drawing.${format}`);
  }
}

async function triggerDownload(response: Response, fallbackName: string): Promise<void> {
  const blob = await response.blob();
  const disp = response.headers.get('Content-Disposition') ?? '';
  const utfMatch = disp.match(/filename\*=UTF-8''([^;]+)/i);
  const asciiMatch = disp.match(/filename="?([^";]+)"?/i);
  const fileName = utfMatch ? decodeURIComponent(utfMatch[1]) : asciiMatch ? asciiMatch[1] : fallbackName;

  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = fileName;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

export const api = new CloudSaasClient();

/**
 * Lightweight zero-dependency SignalR JSON-protocol client over native WebSocket.
 * Connects directly to /hubs/collaboration for live cursors, presence, locks, and revision pushes.
 */
export class SignalRCollabClient {
  private ws: WebSocket | null = null;
  private pingTimer: number | null = null;
  private invocationId = 1;
  private disposed = false;
  private handshakeDone = false;
  private pendingQueue: string[] = [];

  onPresence?: (event: DrawingPresenceChangedEvent) => void;
  onDrawingChanged?: (event: DrawingChangedEvent) => void;
  onLockChanged?: (event: DrawingLockChangedEvent) => void;
  onScenePatch?: (event: DrawingScenePatchEvent) => void;

  connect(token: string, workspaceId: string, drawingId: string) {
    this.dispose();
    this.disposed = false;
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = `${proto}//${location.host}/hubs/collaboration?access_token=${encodeURIComponent(token)}`;
    const ws = new WebSocket(wsUrl);
    this.ws = ws;

    ws.onopen = () => {
      if (this.disposed) return;
      this.handshakeDone = false;
      ws.send('{"protocol":"json","version":1}\x1e');
      this.invoke('JoinDrawing', [workspaceId, drawingId]);
      this.pingTimer = window.setInterval(() => {
        if (ws.readyState === WebSocket.OPEN && this.handshakeDone) {
          ws.send('{"type":6}\x1e');
        }
      }, 15_000);
    };

    ws.onmessage = (ev) => {
      if (typeof ev.data !== 'string') return;
      const frames = ev.data.split('\x1e').filter(Boolean);
      for (const raw of frames) {
        try {
          const msg = JSON.parse(raw) as {
            type?: number;
            target?: string;
            arguments?: unknown[];
            error?: string;
          };
          if (!this.handshakeDone && msg.type === undefined) {
            if (!msg.error) {
              this.handshakeDone = true;
              for (const queued of this.pendingQueue) ws.send(queued);
              this.pendingQueue = [];
            }
            continue;
          }
          if (msg.type === 1 && msg.target && Array.isArray(msg.arguments) && msg.arguments.length > 0) {
            const payload = msg.arguments[0];
            if (msg.target === 'PresenceUpdated') this.onPresence?.(payload as DrawingPresenceChangedEvent);
            else if (msg.target === 'DrawingChanged') this.onDrawingChanged?.(payload as DrawingChangedEvent);
            else if (msg.target === 'LockChanged') this.onLockChanged?.(payload as DrawingLockChangedEvent);
            else if (msg.target === 'ScenePatch') this.onScenePatch?.(payload as DrawingScenePatchEvent);
          }
        } catch {
          // Ignore malformed frame
        }
      }
    };
  }

  updateCursor(drawingId: string, worldX: number, worldY: number, activeTool: string) {
    if (!this.handshakeDone || !this.ws || this.ws.readyState !== WebSocket.OPEN) return;
    this.invoke('UpdateCursor', [drawingId, worldX, worldY, activeTool]);
  }

  broadcastScenePatch(
    drawingId: string,
    op: string,
    upsertedEntities: CadSceneEntityDto[] | null,
    deletedEntityIds: number[] | null,
    layers: CadSceneLayerDto[] | null,
  ) {
    if (!this.handshakeDone || !this.ws || this.ws.readyState !== WebSocket.OPEN) return;
    this.invoke('BroadcastScenePatch', [drawingId, op, upsertedEntities, deletedEntityIds, layers]);
  }

  private invoke(target: string, args: unknown[]) {
    const frame = JSON.stringify({ type: 1, invocationId: String(this.invocationId++), target, arguments: args }) + '\x1e';
    if (this.ws && this.ws.readyState === WebSocket.OPEN && this.handshakeDone) {
      this.ws.send(frame);
    } else {
      this.pendingQueue.push(frame);
    }
  }

  dispose() {
    this.disposed = true;
    this.handshakeDone = false;
    this.pendingQueue = [];
    if (this.pingTimer !== null) {
      clearInterval(this.pingTimer);
      this.pingTimer = null;
    }
    if (this.ws) {
      try {
        this.ws.close();
      } catch {
        // ignore
      }
      this.ws = null;
    }
  }
}
