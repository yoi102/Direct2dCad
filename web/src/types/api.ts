export type WorkspaceRole = 'Viewer' | 'Editor' | 'Owner';
export type WorkspacePlanTier = 'Free' | 'Pro' | 'Team' | 'Enterprise';
export type CloudExportFormat = 'd2cad' | 'pdf' | 'svg' | 'dxf' | 'png';

export type CadFillPattern = 'none' | 'solid' | 'diagonal' | 'cross' | 'horizontal' | 'vertical';

export type CadLineType = 'continuous' | 'dashed' | 'center' | 'dotted';

export interface ServerCapabilitiesDto {
  product: string;
  version: string;
  databaseProvider: string;
  allowsSelfRegistration: boolean;
  realtimeEnabled: boolean;
  exportFormats: string[];
  demoAccountEmail?: string | null;
  demoAccountPassword?: string | null;
}

export interface UserSessionDto {
  id: string;
  createdAtUtc: string;
  expiresAtUtc: string;
  ipAddress?: string | null;
  userAgent?: string | null;
  isActive: boolean;
}

export interface WorkspaceApiKeyDto {
  id: string;
  workspaceId: string;
  name: string;
  keyPrefix: string;
  role: WorkspaceRole;
  createdAtUtc: string;
  expiresAtUtc?: string | null;
  lastUsedAtUtc?: string | null;
  createdByName: string;
}

export interface CreatedWorkspaceApiKeyDto {
  key: WorkspaceApiKeyDto;
  secretKey: string;
}

export interface DrawingCommentDto {
  id: string;
  drawingId: string;
  authorUserId: string;
  authorName: string;
  body: string;
  worldX?: number | null;
  worldY?: number | null;
  isResolved: boolean;
  resolvedByName?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface UserProfileDto {
  id: string;
  email: string;
  displayName: string;
  createdAtUtc: string;
}

export interface WorkspaceDto {
  id: string;
  slug: string;
  name: string;
  role: WorkspaceRole;
  createdAtUtc: string;
  planTier: WorkspacePlanTier;
}

export interface AuthResponse {
  accessToken: string;
  expiresAtUtc: string;
  user: UserProfileDto;
  workspaces: WorkspaceDto[];
  refreshToken?: string | null;
  refreshExpiresAtUtc?: string | null;
}

export interface WorkspaceUsageDto {
  workspaceId: string;
  planTier: WorkspacePlanTier;
  drawingCount: number;
  maxDrawings: number;
  storageBytes: number;
  maxStorageBytes: number;
  memberCount: number;
  maxMembers: number;
  activeShareLinkCount: number;
  maxShareLinks: number;
}

export interface WorkspaceMemberDto {
  userId: string;
  email: string;
  displayName: string;
  role: WorkspaceRole;
  joinedAtUtc: string;
}

export interface WorkspaceInvitationDto {
  id: string;
  workspaceId: string;
  workspaceName: string;
  email: string;
  role: WorkspaceRole;
  token: string;
  createdAtUtc: string;
  expiresAtUtc: string;
  invitedByName: string;
  acceptedAtUtc?: string | null;
}

export interface DrawingLockDto {
  drawingId: string;
  holderUserId: string;
  holderDisplayName: string;
  acquiredAtUtc: string;
  expiresAtUtc: string;
}

export interface DrawingSummaryDto {
  id: string;
  workspaceId: string;
  name: string;
  description?: string | null;
  currentVersion: number;
  sizeBytes: number;
  entityCount: number;
  createdAtUtc: string;
  updatedAtUtc: string;
  updatedByName: string;
  activeLock?: DrawingLockDto | null;
  thumbnailUrl: string;
}

export interface DrawingRevisionDto {
  version: number;
  sizeBytes: number;
  entityCount: number;
  sha256: string;
  comment?: string | null;
  createdAtUtc: string;
  createdByName: string;
}

export interface SaveDrawingResponse {
  drawingId: string;
  version: number;
  sha256: string;
  sizeBytes: number;
  entityCount: number;
  updatedAtUtc: string;
}

export interface DrawingShareLinkDto {
  id: string;
  drawingId: string;
  token: string;
  sharePath: string;
  label?: string | null;
  requiresPassword: boolean;
  allowExport: boolean;
  viewCount: number;
  createdAtUtc: string;
  expiresAtUtc?: string | null;
  lastAccessedAtUtc?: string | null;
  createdByName: string;
}

export interface PublicShareInfoDto {
  token: string;
  drawingName: string;
  workspaceName: string;
  version: number;
  entityCount: number;
  label?: string | null;
  requiresPassword: boolean;
  allowExport: boolean;
  updatedAtUtc: string;
  expiresAtUtc?: string | null;
}

export interface UnlockShareResponse {
  accessToken: string;
  expiresAtUtc: string;
}

export interface AuditLogEntryDto {
  id: string;
  workspaceId?: string | null;
  actorUserId?: string | null;
  actorEmail: string;
  action: string;
  resourceType: string;
  resourceId?: string | null;
  summary: string;
  ipAddress?: string | null;
  createdAtUtc: string;
}

export interface ReadinessCheckDto {
  status: string;
  durationMs: number;
  detail?: string | null;
}

export interface ServerReadinessDto {
  status: string;
  utc: string;
  checks: Record<string, ReadinessCheckDto>;
}

export interface CadScenePointDto {
  x: number;
  y: number;
}

export interface CadSceneSegmentDto {
  x1: number;
  y1: number;
  x2: number;
  y2: number;
}

export interface CadSceneBoundsDto {
  minX: number;
  minY: number;
  maxX: number;
  maxY: number;
}

export interface CadSceneLayerDto {
  id: number;
  name: string;
  colorHex: string;
  lineWeight: number;
  isVisible: boolean;
  isLocked: boolean;
  isFrozen?: boolean;
}

export type CadEntityKind =
  | 'line'
  | 'circle'
  | 'arc'
  | 'rectangle'
  | 'polyline'
  | 'ellipse'
  | 'text'
  | 'dimension'
  | 'spline'
  | 'curve';

export interface CadSceneEntityDto {
  id: number;
  kind: CadEntityKind;
  layerId: number;
  name: string;
  colorHex: string;
  useLayerColor: boolean;
  lineWeight: number;
  isVisible?: boolean;
  isLocked?: boolean;
  x1?: number;
  y1?: number;
  x2?: number;
  y2?: number;
  cx?: number;
  cy?: number;
  radius?: number;
  radiusX?: number;
  radiusY?: number;
  startAngle?: number;
  sweepAngle?: number;
  rotation?: number;
  x?: number;
  y?: number;
  width?: number;
  height?: number;
  cornerRadiusX?: number;
  cornerRadiusY?: number;
  points?: CadScenePointDto[];
  closed?: boolean;
  text?: string;
  textHeight?: number;
  dimKind?: string;
  px?: number;
  py?: number;
  displayText?: string;
  measurement?: number;
  segments?: CadSceneSegmentDto[];
  readOnlyGeometry?: boolean;
  lineType?: CadLineType;
  fillPattern?: CadFillPattern;
  fillColorHex?: string;
  fillOpacity?: number;
  blockName?: string;
  zIndex?: number;
}

export interface CadSceneDocumentDto {
  drawingId: string;
  workspaceId: string;
  name: string;
  version: number;
  unit: string;
  canEdit: boolean;
  bounds: CadSceneBoundsDto;
  layers: CadSceneLayerDto[];
  entities: CadSceneEntityDto[];
}

export interface SaveCadSceneRequest {
  expectedVersion: number;
  comment?: string;
  layers: CadSceneLayerDto[];
  entities: CadSceneEntityDto[];
}

export interface DrawingPresenceDto {
  userId: string;
  displayName: string;
  joinedAtUtc: string;
  cursorWorldX?: number | null;
  cursorWorldY?: number | null;
  activeTool?: string | null;
}

export interface DrawingChangedEvent {
  workspaceId: string;
  drawingId: string;
  version: number;
  updatedByUserId: string;
  updatedByName: string;
  updatedAtUtc: string;
  comment?: string | null;
}

export interface DrawingLockChangedEvent {
  workspaceId: string;
  drawingId: string;
  lock?: DrawingLockDto | null;
}

export interface DrawingPresenceChangedEvent {
  workspaceId: string;
  drawingId: string;
  collaborators: DrawingPresenceDto[];
}

export interface CloudApiErrorDto {
  code: string;
  message: string;
  currentVersion?: number | null;
  activeLock?: DrawingLockDto | null;
}

export interface DrawingScenePatchEvent {
  workspaceId: string;
  drawingId: string;
  actorUserId: string;
  actorName: string;
  op: string;
  upsertedEntities?: CadSceneEntityDto[] | null;
  deletedEntityIds?: number[] | null;
  layers?: CadSceneLayerDto[] | null;
}

export interface DeletedDrawingSummaryDto {
  id: string;
  workspaceId: string;
  name: string;
  description?: string | null;
  currentVersion: number;
  entityCount: number;
  sizeBytes: number;
  deletedAtUtc: string;
  purgeAtUtc: string;
  deletedByName: string;
}

export interface ForgotPasswordResponse {
  sent: boolean;
  devResetToken?: string | null;
}

export interface CheckoutSessionDto {
  sessionId: string;
  checkoutUrl: string;
  targetPlan: WorkspacePlanTier;
  currency: string;
  amountCents: number;
  simulatedMode: boolean;
}

export interface BillingEventDto {
  id: string;
  eventType: string;
  planTier: WorkspacePlanTier;
  amountCents: number;
  currency: string;
  status: string;
  summary: string;
  createdAtUtc: string;
}

export interface WorkspaceAiSettingsDto {
  provider: string;
  endpoint: string;
  model: string;
  hasApiKey: boolean;
  maskedApiKey?: string | null;
  dailyUsed: number;
  dailyLimit: number;
  visionSupported: boolean;
}

export interface CadAiChatTurnDto {
  role: 'user' | 'assistant';
  content: string;
}

export interface CadAiToolReceiptDto {
  tool: string;
  summary: string;
  succeeded: boolean;
}

export interface CadAiChatResponse {
  reply: string;
  providerUsed: string;
  modelUsed: string;
  toolReceipts: CadAiToolReceiptDto[];
  addedLayers: CadSceneLayerDto[];
  addedEntities: CadSceneEntityDto[];
  updatedEntities: CadSceneEntityDto[];
  deletedEntityIds: number[];
  dailyUsed: number;
  dailyLimit: number;
}

export interface CadAuditIssueDto {
  id: string;
  code: string;
  severity: 'error' | 'warning' | 'info';
  title: string;
  description: string;
  worldX?: number | null;
  worldY?: number | null;
  affectedEntityIds: number[];
  autoFixable: boolean;
}

export interface CadAuditResponse {
  score: number;
  issueCount: number;
  issues: CadAuditIssueDto[];
  summary: string;
}

export interface CadBomLayerRowDto {
  layerName: string;
  entityCount: number;
  totalLength: number;
  totalArea: number;
}

export interface CadBomHoleGroupDto {
  diameter: number;
  count: number;
  layerName: string;
}

export interface CadBomResponse {
  totalEntities: number;
  totalLength: number;
  totalArea: number;
  envelopeWidth: number;
  envelopeHeight: number;
  byLayer: CadBomLayerRowDto[];
  holeSchedule: CadBomHoleGroupDto[];
  csv: string;
  markdown: string;
}
