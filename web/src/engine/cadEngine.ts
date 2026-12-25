import type {
  CadAuditIssueDto,
  CadFillPattern,
  CadSceneBoundsDto,
  CadSceneEntityDto,
  CadSceneLayerDto,
  CadScenePointDto,
  DrawingCommentDto,
  DrawingPresenceDto,
  DrawingScenePatchEvent,
} from '../types/api';
import {
  applyEntityGripDrag,
  getEntityGrips,
  mirrorEntityCopy,
  offsetEntityCopy,
  rotateEntityCopy,
  scaleEntityCopy,
  translateEntityCopy,
} from './cadTransforms';
import {
  chamferTwoLines,
  createPolarArrayCopies,
  createRectangularArrayCopies,
  createRegularPolygonEntity,
  explodeEntityToLines,
  extendEntityAtPoint,
  filletTwoLines,
  findNearbyIntersections,
  findPerpendicularPoint,
  joinLinesIntoPolyline,
  trimEntityAtPoint,
} from './cadGeometryOps';

export type CadTool =
  | 'select'
  | 'line'
  | 'polyline'
  | 'spline'
  | 'rectangle'
  | 'circle'
  | 'arc'
  | 'ellipse'
  | 'polygon'
  | 'hatch'
  | 'text'
  | 'dimension'
  | 'dimradius'
  | 'dimdiameter'
  | 'dimangular'
  | 'measure'
  | 'area'
  | 'move'
  | 'copy'
  | 'rotate'
  | 'mirror'
  | 'offset'
  | 'scale'
  | 'trim'
  | 'extend'
  | 'fillet'
  | 'chamfer'
  | 'matchprop'
  | 'comment';

export interface CadBlockDef {
  name: string;
  entities: CadSceneEntityDto[];
  createdAt: string;
}

export type SnapKind =
  | 'none'
  | 'endpoint'
  | 'midpoint'
  | 'center'
  | 'quadrant'
  | 'intersection'
  | 'perpendicular'
  | 'grid';

export interface OsnapConfig {
  endpoint: boolean;
  midpoint: boolean;
  center: boolean;
  quadrant: boolean;
  intersection: boolean;
  perpendicular: boolean;
  grid: boolean;
}

export interface SnapResult {
  x: number;
  y: number;
  kind: SnapKind;
}

export interface DynamicInputState {
  visible: boolean;
  screenX: number;
  screenY: number;
  prompt: string;
  mode: 'xy' | 'polar' | 'rect' | 'radius' | 'angle' | 'factor' | 'distance';
  primaryLabel: string;
  primaryValue: string;
  secondaryLabel?: string;
  secondaryValue?: string;
  tool: CadTool;
}

export interface CanvasContextMenuRequest {
  clientX: number;
  clientY: number;
  worldX: number;
  worldY: number;
  hitEntityId: number | null;
  hitEntityKind: string | null;
  selectedCount: number;
  tool: CadTool;
  isDrafting: boolean;
  lastCommand: string | null;
  canExplode: boolean;
  canJoin: boolean;
  isLayerIsolated: boolean;
}

export interface EngineStatusSnapshot {
  worldX: number;
  worldY: number;
  zoom: number;
  snapKind: SnapKind;
  tool: CadTool;
  entityCount: number;
  selectedCount: number;
  canUndo: boolean;
  canRedo: boolean;
  measureSummary: string | null;
  isLayerIsolated: boolean;
  dynamicInputEnabled: boolean;
  orthoEnabled: boolean;
  polarEnabled: boolean;
  polarIncrementDeg: number;
  snapEnabled: boolean;
  gridVisible: boolean;
  hasClipboard: boolean;
}

export interface EngineCallbacks {
  onSceneChanged?: (entities: CadSceneEntityDto[], layers: CadSceneLayerDto[], dirty: boolean) => void;
  onSelectionChanged?: (selectedIds: number[]) => void;
  onStatusChanged?: (status: EngineStatusSnapshot) => void;
  onCursorWorldMoved?: (worldX: number, worldY: number, tool: CadTool) => void;
  onRequestTextPlacement?: (worldX: number, worldY: number) => void;
  onRequestCommentPlacement?: (worldX: number, worldY: number) => void;
  onCommentPinClicked?: (commentId: string) => void;
  onToolChanged?: (tool: CadTool) => void;
  onCommandMessage?: (msg: string) => void;
  onCommandLog?: (entry: { text: string; kind: 'cmd' | 'info' | 'warn' }) => void;
  onDynamicInputChanged?: (state: DynamicInputState) => void;
  onContextMenuRequested?: (req: CanvasContextMenuRequest) => void;
  onOpenLayerManager?: () => void;
  onOpenArrayModal?: () => void;
  onOpenBlockLibrary?: () => void;
  onOpenAiPanel?: () => void;
  onLocalScenePatch?: (
    op: string,
    upserted: CadSceneEntityDto[] | null,
    deleted: number[] | null,
    layers: CadSceneLayerDto[] | null,
  ) => void;
}

interface UndoEntry {
  entities: CadSceneEntityDto[];
  layers: CadSceneLayerDto[];
}

const COLLAB_COLORS = ['#38bdf8', '#f472b6', '#a78bfa', '#34d399', '#fbbf24', '#fb7185'];
const MODIFY_TOOLS: ReadonlySet<CadTool> = new Set(['move', 'copy', 'rotate', 'mirror', 'offset', 'scale']);

export class CadCanvasEngine {
  private canvas: HTMLCanvasElement;
  private ctx: CanvasRenderingContext2D;
  private resizeObserver: ResizeObserver;
  private callbacks: EngineCallbacks;

  private cssWidth = 800;
  private cssHeight = 600;
  private dpr = window.devicePixelRatio || 1;

  // Viewport: screenX = worldX * zoom + panX, screenY = -worldY * zoom + panY (CAD Y-up!)
  private zoom = 2.0;
  private panX = 400;
  private panY = 300;

  private layers: CadSceneLayerDto[] = [];
  private entities: CadSceneEntityDto[] = [];
  private activeLayerId = 1;
  private nextLocalId = -1;

  private selectedIds = new Set<number>();
  private hoveredId: number | null = null;
  private tool: CadTool = 'select';
  private readOnly = false;
  private darkTheme = true;
  private showGrid = true;
  private snapEnabled = true;
  private orthoEnabled = false;
  private polarEnabled = true;
  private polarIncrementDeg = 30;
  private activePolarRay: { anchor: CadScenePointDto; angleDeg: number } | null = null;
  private activeHatchPattern: CadFillPattern = 'diagonal';
  private dynamicInputEnabled = true;
  private osnap: OsnapConfig = {
    endpoint: true,
    midpoint: true,
    center: true,
    quadrant: true,
    intersection: true,
    perpendicular: true,
    grid: true,
  };

  // Interactive drafting / modify state
  private draftPoints: CadScenePointDto[] = [];
  private offsetSourceId: number | null = null;
  private firstPickEntityId: number | null = null;
  private matchSourceEntity: CadSceneEntityDto | null = null;
  private polygonSides = 6;
  private filletRadius = 10;
  private chamferDist = 10;
  private lastCommand: string | null = null;
  private preIsolateVisibility: Map<number, boolean> | null = null;
  private cursorWorld: SnapResult = { x: 0, y: 0, kind: 'none' };
  private cursorScreen = { x: 0, y: 0 };
  private cursorInside = false;
  private shiftHeld = false;
  private spaceHeld = false;

  // Panning / dragging / grip editing / marquee state
  private isPanning = false;
  private panStartScreen = { x: 0, y: 0 };
  private panStartOrigin = { x: 0, y: 0 };
  private isDraggingSelection = false;
  private dragStartWorld = { x: 0, y: 0 };
  private dragSnapshot: Map<number, CadSceneEntityDto> | null = null;
  private activeGripDrag: { entityId: number; gripIndex: number; original: CadSceneEntityDto } | null = null;
  private marqueeStartScreen: { x: number; y: number } | null = null;
  private marqueeCurrentScreen: { x: number; y: number } | null = null;

  // Touch gesture state (mobile/tablet pan + pinch zoom)
  private activeTouchMode: 'none' | 'pan' | 'pinch' = 'none';
  private touchStartPos = { x: 0, y: 0 };
  private touchStartOrigin = { x: 0, y: 0 };
  private pinchStartDist = 0;
  private pinchStartZoom = 1;
  private pinchWorldCenter = { x: 0, y: 0 };

  // Measure caliper state (non-destructive, works in Read-Only mode!)
  private measurePoints: CadScenePointDto[] = [];
  private measureSummary: string | null = null;

  // History
  private undoStack: UndoEntry[] = [];
  private redoStack: UndoEntry[] = [];
  private dirty = false;

  // Collaborators & Pinned Review Comments
  private collaborators: DrawingPresenceDto[] = [];
  private currentUserId: string | null = null;
  private comments: DrawingCommentDto[] = [];
  private focusedCommentId: string | null = null;
  private lastCursorBroadcast = 0;

  private rafId: number | null = null;
  private needsRedraw = true;

  constructor(canvas: HTMLCanvasElement, callbacks: EngineCallbacks = {}) {
    this.canvas = canvas;
    const context = canvas.getContext('2d', { alpha: false });
    if (!context) throw new Error('HTML5 Canvas 2D context unavailable.');
    this.ctx = context;
    this.callbacks = callbacks;

    this.resizeObserver = new ResizeObserver(() => this.handleResize());
    this.resizeObserver.observe(canvas);
    this.handleResize();

    this.bindEvents();
    this.scheduleRender();
  }

  // --- Public API ---

  loadScene(
    layers: CadSceneLayerDto[],
    entities: CadSceneEntityDto[],
    bounds?: CadSceneBoundsDto,
    readOnly = false,
  ) {
    this.readOnly = readOnly;
    this.layers = layers.length
      ? structuredClone(layers)
      : [{ id: 1, name: 'DefaultLayer', colorHex: '#4ade80', lineWeight: 0.25, isVisible: true, isLocked: false }];
    this.entities = structuredClone(entities);
    this.activeLayerId = this.layers[0].id;
    const minId = this.entities.reduce((acc, e) => Math.min(acc, e.id), 0);
    this.nextLocalId = Math.min(-1, minId - 1);
    this.selectedIds.clear();
    this.draftPoints = [];
    this.offsetSourceId = null;
    this.measurePoints = [];
    this.measureSummary = null;
    this.undoStack = [];
    this.redoStack = [];
    this.dirty = false;
    if (readOnly && this.tool !== 'select' && this.tool !== 'measure') {
      this.tool = 'select';
    }
    this.zoomToFit(bounds);
    this.emitAll();
    this.requestRedraw();
  }

  setReadOnly(readOnly: boolean) {
    this.readOnly = readOnly;
    if (readOnly && this.tool !== 'select' && this.tool !== 'measure') {
      this.setTool('select');
    }
  }

  setDarkTheme(dark: boolean) {
    this.darkTheme = dark;
    this.requestRedraw();
  }

  setGridVisible(visible: boolean) {
    this.showGrid = visible;
    this.emitStatus();
    this.requestRedraw();
  }

  setSnapEnabled(enabled: boolean) {
    this.snapEnabled = enabled;
    this.emitStatus();
    this.requestRedraw();
  }

  setOrthoEnabled(enabled: boolean) {
    this.orthoEnabled = enabled;
    if (enabled) this.activePolarRay = null;
    this.emitStatus();
    this.requestRedraw();
  }

  setPolarEnabled(enabled: boolean) {
    this.polarEnabled = enabled;
    if (!enabled) this.activePolarRay = null;
    this.emitStatus();
    this.requestRedraw();
  }

  setPolarIncrement(deg: number) {
    this.polarIncrementDeg = Math.max(5, Math.min(90, deg));
    this.emitStatus();
    this.requestRedraw();
  }

  setActiveHatchPattern(pattern: CadFillPattern) {
    this.activeHatchPattern = pattern;
  }

  setDynamicInputEnabled(enabled: boolean) {
    this.dynamicInputEnabled = enabled;
    this.emitDynamicInput();
    this.emitStatus();
  }

  setOsnapConfig(patch: Partial<OsnapConfig>) {
    this.osnap = { ...this.osnap, ...patch };
    this.requestRedraw();
  }

  getOsnapConfig(): OsnapConfig {
    return { ...this.osnap };
  }

  getLastCommand(): string | null {
    return this.lastCommand;
  }

  repeatLastCommand() {
    if (this.lastCommand) {
      this.executeCommand(this.lastCommand);
    }
  }

  finishActiveDraft(closePolyline = false) {
    if (this.tool === 'polyline' && this.draftPoints.length >= 2) {
      this.commitPolyline(closePolyline);
    } else if (this.tool === 'spline' && this.draftPoints.length >= 2) {
      this.commitSpline(closePolyline);
    } else if (this.tool === 'area' && this.measurePoints.length >= 3) {
      this.finalizeAreaMeasurement();
    } else {
      this.cancelActiveAction();
    }
  }

  undoLastDraftPoint() {
    if (this.draftPoints.length > 0) {
      this.draftPoints.pop();
      this.emitDynamicInput();
      this.requestRedraw();
    }
  }

  cancelActiveAction() {
    this.draftPoints = [];
    this.offsetSourceId = null;
    this.firstPickEntityId = null;
    this.matchSourceEntity = null;
    this.measurePoints = [];
    this.measureSummary = null;
    if (this.tool !== 'select') this.setTool('select');
    this.emitDynamicInput();
    this.emitStatus();
    this.requestRedraw();
  }

  setCollaborators(collaborators: DrawingPresenceDto[], currentUserId: string | null) {
    this.collaborators = collaborators;
    this.currentUserId = currentUserId;
    this.requestRedraw();
  }

  setComments(comments: DrawingCommentDto[], focusedCommentId: string | null = null) {
    this.comments = comments;
    this.focusedCommentId = focusedCommentId;
    this.requestRedraw();
  }

  focusWorldPoint(wx: number, wy: number) {
    this.panX = this.cssWidth * 0.5 - wx * this.zoom;
    this.panY = this.cssHeight * 0.5 + wy * this.zoom;
    this.emitStatus();
    this.requestRedraw();
  }

  setActiveLayer(layerId: number) {
    if (this.layers.some((l) => l.id === layerId)) {
      this.activeLayerId = layerId;
      this.requestRedraw();
    }
  }

  getActiveLayerId(): number {
    return this.activeLayerId;
  }

  setTool(tool: CadTool) {
    if (this.readOnly && tool !== 'select' && tool !== 'measure') {
      return;
    }
    if (MODIFY_TOOLS.has(tool) && tool !== 'offset' && this.selectedIds.size === 0) {
      this.logCommand(`Select at least one entity before running ${tool.toUpperCase()}.`, 'warn');
      return;
    }
    if (tool !== 'select') this.lastCommand = tool.toUpperCase();
    this.tool = tool;
    this.draftPoints = [];
    this.offsetSourceId = null;
    this.firstPickEntityId = null;
    this.matchSourceEntity = null;
    if (tool !== 'measure') {
      this.measurePoints = [];
      this.measureSummary = null;
    }
    this.canvas.style.cursor = tool === 'select' ? 'default' : 'crosshair';
    this.callbacks.onToolChanged?.(tool);
    if (tool === 'line') this.logCommand('LINE: Specify first point (or type X,Y)', 'info');
    else if (tool === 'polyline') this.logCommand('POLYLINE: Specify points (C to close, Enter to finish)', 'info');
    else if (tool === 'rectangle') this.logCommand('RECTANGLE: Specify first corner', 'info');
    else if (tool === 'circle') this.logCommand('CIRCLE: Specify center point', 'info');
    else if (tool === 'polygon') this.logCommand(`POLYGON (${this.polygonSides} sides): Type sides count or specify center point`, 'info');
    else if (tool === 'spline') this.logCommand('SPLINE: Click fit points (Enter to finish, C to close)', 'info');
    else if (tool === 'hatch') this.logCommand(`HATCH (${this.activeHatchPattern}): Click any closed circle, rectangle, ellipse, or polyline`, 'info');
    else if (tool === 'dimradius') this.logCommand('DIMRADIUS: Click a circle or arc to place radius dimension', 'info');
    else if (tool === 'dimdiameter') this.logCommand('DIMDIAMETER: Click a circle or arc to place diameter dimension', 'info');
    else if (tool === 'dimangular') this.logCommand('DIMANGULAR: Click vertex point, then point on ray 1, then point on ray 2', 'info');
    else if (tool === 'area') this.logCommand('AREA: Click polygon vertices (Enter to finish & compute area/perimeter)', 'info');
    else if (tool === 'move') this.logCommand('MOVE: Specify base point', 'info');
    else if (tool === 'copy') this.logCommand('COPY: Specify base point', 'info');
    else if (tool === 'rotate') this.logCommand('ROTATE: Specify center point (then angle° or 2nd point)', 'info');
    else if (tool === 'mirror') this.logCommand('MIRROR: Specify first point of mirror axis', 'info');
    else if (tool === 'offset') this.logCommand('OFFSET: Click entity to offset, then click side or enter distance', 'info');
    else if (tool === 'scale') this.logCommand('SCALE: Specify base point (then scale factor or reference)', 'info');
    else if (tool === 'trim') this.logCommand('TRIM: Click segment to trim between cutting intersections', 'info');
    else if (tool === 'extend') this.logCommand('EXTEND: Click near line end to extend to nearest boundary', 'info');
    else if (tool === 'fillet') this.logCommand(`FILLET (R=${this.filletRadius}): Click 1st line, or type "R <radius>"`, 'info');
    else if (tool === 'chamfer') this.logCommand(`CHAMFER (D=${this.chamferDist}): Click 1st line, or type "D <dist>"`, 'info');
    else if (tool === 'matchprop') this.logCommand('MATCHPROP: Pick source entity, then click target entities', 'info');
    else if (tool === 'comment') this.logCommand('COMMENT: Click canvas location to drop a review pin', 'info');
    this.emitDynamicInput();
    this.emitStatus();
    this.requestRedraw();
  }

  getTool(): CadTool {
    return this.tool;
  }

  getSceneData(): { layers: CadSceneLayerDto[]; entities: CadSceneEntityDto[] } {
    return {
      layers: structuredClone(this.layers),
      entities: structuredClone(this.entities),
    };
  }

  markSaved() {
    this.dirty = false;
    this.callbacks.onSceneChanged?.(structuredClone(this.entities), structuredClone(this.layers), false);
  }

  selectEntity(id: number | null, focus = false) {
    if (id !== null && this.tool !== 'select') {
      this.tool = 'select';
      this.draftPoints = [];
      this.canvas.style.cursor = 'default';
      this.callbacks.onToolChanged?.('select');
      this.emitDynamicInput();
    }
    this.selectedIds.clear();
    if (id !== null) {
      const entity = this.entities.find((e) => e.id === id);
      if (entity) {
        this.selectedIds.add(id);
        if (focus) {
          const b = this.computeEntityBounds(entity);
          if (b) {
            const pad = Math.max(20, Math.max(b.maxX - b.minX, b.maxY - b.minY) * 0.6);
            this.zoomToFit({ minX: b.minX - pad, minY: b.minY - pad, maxX: b.maxX + pad, maxY: b.maxY + pad });
          }
        }
      }
    }
    this.emitSelection();
    this.requestRedraw();
  }

  updateEntity(id: number, updater: (entity: CadSceneEntityDto) => CadSceneEntityDto) {
    if (this.readOnly) return;
    const idx = this.entities.findIndex((e) => e.id === id);
    if (idx < 0) return;
    this.pushUndo();
    const updated = updater(structuredClone(this.entities[idx]));
    this.entities[idx] = updated;
    this.dirty = true;
    this.callbacks.onLocalScenePatch?.('upsert', [structuredClone(updated)], null, null);
    this.emitAll();
    this.requestRedraw();
  }

  updateSelectedEntities(updater: (entity: CadSceneEntityDto) => CadSceneEntityDto) {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    const changed: CadSceneEntityDto[] = [];
    this.entities = this.entities.map((ent) => {
      if (!this.selectedIds.has(ent.id) || this.isEntityLocked(ent)) return ent;
      const next = updater(structuredClone(ent));
      changed.push(structuredClone(next));
      return next;
    });
    if (changed.length > 0) {
      this.dirty = true;
      this.callbacks.onLocalScenePatch?.('upsert', changed, null, null);
      this.emitAll();
      this.requestRedraw();
    }
  }

  bringSelectedToFront() {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    const rest = this.entities.filter((e) => !this.selectedIds.has(e.id));
    const sel = this.entities.filter((e) => this.selectedIds.has(e.id));
    this.entities = [...rest, ...sel].map((e, idx) => ({ ...e, zIndex: idx }));
    this.dirty = true;
    this.logCommand(`Brought ${sel.length} entity(s) to front.`, 'info');
    this.emitAll();
    this.requestRedraw();
  }

  sendSelectedToBack() {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    const rest = this.entities.filter((e) => !this.selectedIds.has(e.id));
    const sel = this.entities.filter((e) => this.selectedIds.has(e.id));
    this.entities = [...sel, ...rest].map((e, idx) => ({ ...e, zIndex: idx }));
    this.dirty = true;
    this.logCommand(`Sent ${sel.length} entity(s) to back.`, 'info');
    this.emitAll();
    this.requestRedraw();
  }

  copySelectedToClipboard(cut = false): number {
    if (this.selectedIds.size === 0) return 0;
    const selected = this.entities.filter((e) => this.selectedIds.has(e.id));
    if (selected.length === 0) return 0;

    let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    for (const e of selected) {
      const b = this.computeEntityBounds(e);
      if (!b) continue;
      minX = Math.min(minX, b.minX);
      minY = Math.min(minY, b.minY);
      maxX = Math.max(maxX, b.maxX);
      maxY = Math.max(maxY, b.maxY);
    }
    const cx = Number.isFinite(minX) ? (minX + maxX) * 0.5 : 0;
    const cy = Number.isFinite(minY) ? (minY + maxY) * 0.5 : 0;
    const normalized = selected.map((e) => translateEntityCopy(e, -cx, -cy));
    localStorage.setItem('d2dcad_clipboard_v1', JSON.stringify({ entities: normalized, baseX: cx, baseY: cy }));

    if (cut && !this.readOnly) {
      this.deleteSelected();
      this.logCommand(`Cut ${selected.length} entity(s) to clipboard.`, 'info');
    } else {
      this.logCommand(`Copied ${selected.length} entity(s) to clipboard (Ctrl+V to paste).`, 'info');
    }
    this.emitStatus();
    return selected.length;
  }

  pasteFromClipboard(targetWorld?: CadScenePointDto): number {
    if (this.readOnly) return 0;
    const raw = localStorage.getItem('d2dcad_clipboard_v1');
    if (!raw) return 0;
    try {
      const parsed = JSON.parse(raw) as { entities: CadSceneEntityDto[]; baseX: number; baseY: number };
      if (!Array.isArray(parsed.entities) || parsed.entities.length === 0) return 0;
      const dest = targetWorld ?? (this.cursorInside ? { x: this.cursorWorld.x, y: this.cursorWorld.y } : { x: parsed.baseX + 20, y: parsed.baseY - 20 });
      this.pushUndo();
      const pasted: CadSceneEntityDto[] = [];
      const newIds: number[] = [];
      for (const src of parsed.entities) {
        const placed = translateEntityCopy(src, dest.x, dest.y);
        placed.id = this.nextLocalId--;
        if (!this.layers.some((l) => l.id === placed.layerId)) placed.layerId = this.activeLayerId;
        this.entities.push(placed);
        pasted.push(structuredClone(placed));
        newIds.push(placed.id);
      }
      this.selectedIds = new Set(newIds);
      this.dirty = true;
      this.callbacks.onLocalScenePatch?.('upsert', pasted, null, null);
      this.logCommand(`Pasted ${pasted.length} entity(s) at (${dest.x.toFixed(1)}, ${dest.y.toFixed(1)}).`, 'info');
      this.emitAll();
      this.requestRedraw();
      return pasted.length;
    } catch {
      return 0;
    }
  }

  listBlocks(): CadBlockDef[] {
    try {
      const raw = localStorage.getItem('d2dcad_blocks_v1');
      if (!raw) return [];
      const arr = JSON.parse(raw) as CadBlockDef[];
      return Array.isArray(arr) ? arr : [];
    } catch {
      return [];
    }
  }

  createBlockFromSelection(name: string): CadBlockDef | null {
    const trimmed = name.trim();
    if (!trimmed || this.selectedIds.size === 0) return null;
    const selected = this.entities.filter((e) => this.selectedIds.has(e.id));
    if (selected.length === 0) return null;

    let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    for (const e of selected) {
      const b = this.computeEntityBounds(e);
      if (!b) continue;
      minX = Math.min(minX, b.minX);
      minY = Math.min(minY, b.minY);
      maxX = Math.max(maxX, b.maxX);
      maxY = Math.max(maxY, b.maxY);
    }
    const cx = Number.isFinite(minX) ? (minX + maxX) * 0.5 : 0;
    const cy = Number.isFinite(minY) ? (minY + maxY) * 0.5 : 0;
    const def: CadBlockDef = {
      name: trimmed,
      entities: selected.map((e) => translateEntityCopy(e, -cx, -cy)),
      createdAt: new Date().toISOString(),
    };
    const next = [def, ...this.listBlocks().filter((b) => b.name.toLowerCase() !== trimmed.toLowerCase())];
    localStorage.setItem('d2dcad_blocks_v1', JSON.stringify(next));
    this.logCommand(`BLOCK: Saved reusable block "${trimmed}" (${selected.length} entities).`, 'info');
    return def;
  }

  deleteBlock(name: string) {
    const next = this.listBlocks().filter((b) => b.name !== name);
    localStorage.setItem('d2dcad_blocks_v1', JSON.stringify(next));
  }

  insertBlock(name: string, wx: number, wy: number, scale = 1, rotationDeg = 0): number {
    if (this.readOnly) return 0;
    const def = this.listBlocks().find((b) => b.name === name);
    if (!def || def.entities.length === 0) return 0;
    this.pushUndo();
    const rad = (rotationDeg * Math.PI) / 180;
    const inserted: CadSceneEntityDto[] = [];
    const newIds: number[] = [];
    for (const src of def.entities) {
      let item = scale !== 1 ? scaleEntityCopy(src, 0, 0, scale) : structuredClone(src);
      if (Math.abs(rad) > 1e-5) item = rotateEntityCopy(item, 0, 0, rad);
      item = translateEntityCopy(item, wx, wy);
      item.id = this.nextLocalId--;
      item.blockName = def.name;
      if (!this.layers.some((l) => l.id === item.layerId)) item.layerId = this.activeLayerId;
      this.entities.push(item);
      inserted.push(structuredClone(item));
      newIds.push(item.id);
    }
    this.selectedIds = new Set(newIds);
    this.dirty = true;
    this.callbacks.onLocalScenePatch?.('upsert', inserted, null, null);
    this.logCommand(`INSERT: Placed block "${def.name}" (${inserted.length} entities).`, 'info');
    this.emitAll();
    this.requestRedraw();
    return inserted.length;
  }

  applyAiSceneMutation(
    addedLayers: CadSceneLayerDto[],
    addedEntities: CadSceneEntityDto[],
    updatedEntities: CadSceneEntityDto[],
    deletedEntityIds: number[],
  ) {
    if (this.readOnly) return;
    if (addedLayers.length === 0 && addedEntities.length === 0 && updatedEntities.length === 0 && deletedEntityIds.length === 0) {
      return;
    }
    this.pushUndo();

    const layerIdRemap = new Map<number, number>();
    for (const nl of addedLayers) {
      const existing = this.layers.find((l) => l.name.toLowerCase() === nl.name.toLowerCase());
      if (existing) {
        layerIdRemap.set(nl.id, existing.id);
      } else {
        const nextId = this.layers.reduce((m, l) => Math.max(m, l.id), 0) + 1;
        layerIdRemap.set(nl.id, nextId);
        this.layers.push({ ...nl, id: nextId });
      }
    }

    if (deletedEntityIds.length > 0) {
      const delSet = new Set(deletedEntityIds);
      this.entities = this.entities.filter((e) => !delSet.has(e.id));
    }

    for (const upd of updatedEntities) {
      const idx = this.entities.findIndex((e) => e.id === upd.id);
      if (idx >= 0) {
        this.entities[idx] = { ...upd, layerId: layerIdRemap.get(upd.layerId) ?? upd.layerId };
      }
    }

    const newlyAddedIds: number[] = [];
    const addedCopies: CadSceneEntityDto[] = [];
    for (const add of addedEntities) {
      const copy: CadSceneEntityDto = {
        ...structuredClone(add),
        id: this.nextLocalId--,
        layerId: layerIdRemap.get(add.layerId) ?? (this.layers.some((l) => l.id === add.layerId) ? add.layerId : this.activeLayerId),
      };
      this.entities.push(copy);
      addedCopies.push(copy);
      newlyAddedIds.push(copy.id);
    }

    if (newlyAddedIds.length > 0) this.selectedIds = new Set(newlyAddedIds);
    this.dirty = true;
    this.callbacks.onLocalScenePatch?.('ai_mutation', [...addedCopies, ...updatedEntities], deletedEntityIds, addedLayers.length > 0 ? structuredClone(this.layers) : null);
    this.emitAll();
    if (addedCopies.length > 0) this.zoomToFit();
    this.requestRedraw();
  }

  applyAuditAutoFix(issues: CadAuditIssueDto[]): number {
    if (this.readOnly) return 0;
    const toDelete = new Set<number>();
    const toClose = new Set<number>();
    for (const issue of issues) {
      if (!issue.autoFixable) continue;
      if (issue.code === 'MICRO_SEGMENT' || issue.code === 'DUPLICATE_GEOMETRY') {
        for (const id of issue.affectedEntityIds) toDelete.add(id);
      } else if (issue.code === 'NEAR_CLOSED_POLYLINE') {
        for (const id of issue.affectedEntityIds) toClose.add(id);
      }
    }
    const fixed = toDelete.size + toClose.size;
    if (fixed === 0) return 0;
    this.pushUndo();
    this.entities = this.entities
      .filter((e) => !toDelete.has(e.id))
      .map((e) => (toClose.has(e.id) ? { ...e, closed: true } : e));
    this.dirty = true;
    this.logCommand(`AI DRC Auto-Fix: Cleaned ${toDelete.size} redundant/micro item(s), closed ${toClose.size} contour(s).`, 'info');
    this.emitAll();
    this.requestRedraw();
    return fixed;
  }

  applyRemoteScenePatch(evt: DrawingScenePatchEvent) {
    if (evt.layers && evt.layers.length > 0) {
      for (const l of evt.layers) {
        if (!this.layers.some((x) => x.id === l.id)) this.layers.push(structuredClone(l));
      }
    }
    if (evt.deletedEntityIds && evt.deletedEntityIds.length > 0) {
      const delSet = new Set(evt.deletedEntityIds);
      this.entities = this.entities.filter((e) => !delSet.has(e.id));
    }
    if (evt.upsertedEntities && evt.upsertedEntities.length > 0) {
      for (const item of evt.upsertedEntities) {
        const idx = this.entities.findIndex((e) => e.id === item.id);
        if (idx >= 0) this.entities[idx] = structuredClone(item);
        else this.entities.push(structuredClone(item));
      }
    }
    this.callbacks.onSceneChanged?.(structuredClone(this.entities), structuredClone(this.layers), this.dirty);
    this.requestRedraw();
  }

  updateLayer(layerId: number, patch: Partial<CadSceneLayerDto>) {
    const idx = this.layers.findIndex((l) => l.id === layerId);
    if (idx < 0) return;
    if (!this.readOnly) this.pushUndo();
    this.layers[idx] = { ...this.layers[idx], ...patch };
    if (!this.readOnly) this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  addLayer(name: string, colorHex: string, lineWeight = 0.25) {
    if (this.readOnly) return;
    this.pushUndo();
    const maxId = this.layers.reduce((m, l) => Math.max(m, l.id), 0);
    const created: CadSceneLayerDto = {
      id: maxId + 1,
      name: name.trim() || `Layer ${maxId + 1}`,
      colorHex: colorHex || '#38bdf8',
      lineWeight: Math.max(0.05, Math.min(5, lineWeight)),
      isVisible: true,
      isLocked: false,
      isFrozen: false,
    };
    this.layers.push(created);
    this.activeLayerId = created.id;
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
    return created;
  }

  renameLayer(layerId: number, newName: string) {
    const trimmed = newName.trim();
    if (this.readOnly || !trimmed) return;
    this.updateLayer(layerId, { name: trimmed });
  }

  deleteLayer(layerId: number): boolean {
    if (this.readOnly || this.layers.length <= 1) return false;
    const defaultLayer = this.layers[0];
    if (layerId === defaultLayer.id) {
      this.logCommand('Cannot delete the default layer.', 'warn');
      return false;
    }
    const idx = this.layers.findIndex((l) => l.id === layerId);
    if (idx < 0) return false;

    this.pushUndo();
    const removedName = this.layers[idx].name;
    this.layers.splice(idx, 1);
    for (const ent of this.entities) {
      if (ent.layerId === layerId) ent.layerId = defaultLayer.id;
    }
    if (this.activeLayerId === layerId) this.activeLayerId = defaultLayer.id;
    this.dirty = true;
    this.logCommand(`Deleted layer "${removedName}" (entities moved to "${defaultLayer.name}").`, 'info');
    this.emitAll();
    this.requestRedraw();
    return true;
  }

  isolateLayer(targetLayerId?: number) {
    let keepId = targetLayerId;
    if (keepId === undefined && this.selectedIds.size > 0) {
      const firstId = Array.from(this.selectedIds)[0];
      const ent = this.entities.find((e) => e.id === firstId);
      if (ent) keepId = ent.layerId;
    }
    if (keepId === undefined) keepId = this.activeLayerId;

    if (!this.preIsolateVisibility) {
      this.preIsolateVisibility = new Map(this.layers.map((l) => [l.id, l.isVisible]));
    }
    for (const layer of this.layers) {
      layer.isVisible = layer.id === keepId;
    }
    this.activeLayerId = keepId;
    const kept = this.getLayerById(keepId);
    this.logCommand(`LAYISO: Isolated layer "${kept.name}". Run LAYUNISO to restore.`, 'info');
    this.emitAll();
    this.requestRedraw();
  }

  unisolateLayers() {
    if (this.preIsolateVisibility) {
      for (const layer of this.layers) {
        layer.isVisible = this.preIsolateVisibility.get(layer.id) ?? true;
      }
      this.preIsolateVisibility = null;
    } else {
      for (const layer of this.layers) layer.isVisible = true;
    }
    this.logCommand('LAYUNISO: Restored layer visibility.', 'info');
    this.emitAll();
    this.requestRedraw();
  }

  moveSelectedToLayer(targetLayerId: number) {
    if (this.readOnly || this.selectedIds.size === 0) return;
    if (!this.layers.some((l) => l.id === targetLayerId)) return;
    this.pushUndo();
    const target = this.getLayerById(targetLayerId);
    for (const ent of this.entities) {
      if (this.selectedIds.has(ent.id) && !this.isEntityLocked(ent)) {
        ent.layerId = targetLayerId;
        if (ent.useLayerColor) ent.colorHex = target.colorHex;
      }
    }
    this.dirty = true;
    this.logCommand(`Moved ${this.selectedIds.size} entity(s) to layer "${target.name}".`, 'info');
    this.emitAll();
    this.requestRedraw();
  }

  selectEntitiesOnLayer(layerId: number) {
    const layer = this.getLayerById(layerId);
    if (!this.isLayerRenderable(layer)) return;
    this.selectedIds = new Set(
      this.entities.filter((e) => e.layerId === layerId && e.isVisible !== false).map((e) => e.id),
    );
    this.emitSelection();
    this.requestRedraw();
  }

  selectAll() {
    this.selectedIds = new Set(
      this.entities
        .filter((e) => {
          const layer = this.getLayerById(e.layerId);
          return this.isLayerRenderable(layer) && e.isVisible !== false && !this.isEntityLocked(e);
        })
        .map((e) => e.id),
    );
    this.logCommand(`Selected ${this.selectedIds.size} entities.`, 'info');
    this.emitSelection();
    this.requestRedraw();
  }

  zoomToSelected() {
    if (this.selectedIds.size === 0) {
      this.zoomToFit();
      return;
    }
    let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    for (const id of this.selectedIds) {
      const e = this.entities.find((item) => item.id === id);
      if (!e) continue;
      const b = this.computeEntityBounds(e);
      if (!b) continue;
      minX = Math.min(minX, b.minX);
      minY = Math.min(minY, b.minY);
      maxX = Math.max(maxX, b.maxX);
      maxY = Math.max(maxY, b.maxY);
    }
    if (Number.isFinite(minX)) {
      const pad = Math.max(15, Math.max(maxX - minX, maxY - minY) * 0.35);
      this.zoomToFit({ minX: minX - pad, minY: minY - pad, maxX: maxX + pad, maxY: maxY + pad });
    }
  }

  explodeSelected(): number {
    if (this.readOnly || this.selectedIds.size === 0) return 0;
    const replacements = new Map<number, CadSceneEntityDto[]>();
    for (const id of this.selectedIds) {
      const ent = this.entities.find((e) => e.id === id);
      if (!ent || this.isEntityLocked(ent)) continue;
      const pieces = explodeEntityToLines(ent, () => this.nextLocalId--);
      if (pieces && pieces.length > 0) replacements.set(id, pieces);
    }
    if (replacements.size === 0) {
      this.logCommand('EXPLODE: Select a rectangle or polyline to explode.', 'warn');
      return 0;
    }
    this.pushUndo();
    const nextEntities: CadSceneEntityDto[] = [];
    const nextSelected = new Set<number>();
    for (const ent of this.entities) {
      const pieces = replacements.get(ent.id);
      if (pieces) {
        nextEntities.push(...pieces);
        for (const p of pieces) nextSelected.add(p.id);
      } else {
        nextEntities.push(ent);
      }
    }
    this.entities = nextEntities;
    this.selectedIds = nextSelected;
    this.dirty = true;
    this.logCommand(`EXPLODE: Exploded ${replacements.size} object(s) into ${nextSelected.size} line segments.`, 'info');
    this.emitAll();
    this.requestRedraw();
    return nextSelected.size;
  }

  joinSelected(): boolean {
    if (this.readOnly || this.selectedIds.size < 2) {
      this.logCommand('JOIN: Select at least 2 connected lines or polylines.', 'warn');
      return false;
    }
    const candidates = this.entities.filter((e) => this.selectedIds.has(e.id) && !this.isEntityLocked(e));
    const joined = joinLinesIntoPolyline(candidates, () => this.nextLocalId--);
    if (!joined) {
      this.logCommand('JOIN: No touching endpoints found among selected entities.', 'warn');
      return false;
    }
    this.pushUndo();
    const consumed = new Set(joined.consumedIds);
    this.entities = this.entities.filter((e) => !consumed.has(e.id));
    this.entities.push(joined.joined);
    this.selectedIds = new Set([joined.joined.id]);
    this.dirty = true;
    this.logCommand(`JOIN: Merged ${consumed.size} segments into ${joined.joined.closed ? 'closed ' : ''}polyline.`, 'info');
    this.emitAll();
    this.requestRedraw();
    return true;
  }

  applyRectangularArray(rows: number, cols: number, spacingX: number, spacingY: number): number {
    if (this.readOnly || this.selectedIds.size === 0) return 0;
    const sources = this.entities.filter((e) => this.selectedIds.has(e.id));
    const created = createRectangularArrayCopies(sources, rows, cols, spacingX, spacingY, () => this.nextLocalId--);
    if (created.length === 0) return 0;
    this.pushUndo();
    this.entities.push(...created);
    this.dirty = true;
    this.logCommand(`ARRAY: Created ${created.length} rectangular array copies (${rows}×${cols}).`, 'info');
    this.emitAll();
    this.requestRedraw();
    return created.length;
  }

  applyPolarArray(cx: number, cy: number, count: number, totalAngleDeg: number, rotateItems: boolean): number {
    if (this.readOnly || this.selectedIds.size === 0) return 0;
    const sources = this.entities.filter((e) => this.selectedIds.has(e.id));
    const created = createPolarArrayCopies(sources, cx, cy, count, totalAngleDeg, rotateItems, () => this.nextLocalId--);
    if (created.length === 0) return 0;
    this.pushUndo();
    this.entities.push(...created);
    this.dirty = true;
    this.logCommand(`ARRAY: Created ${created.length} polar array copies (${count} items over ${totalAngleDeg}°).`, 'info');
    this.emitAll();
    this.requestRedraw();
    return created.length;
  }

  commitDynamicInput(primary: number, secondary?: number) {
    if (this.readOnly) return;
    const dyn = this.computeDynamicInputState();
    if (!dyn.visible) return;

    if (dyn.mode === 'xy') {
      const y = secondary !== undefined && Number.isFinite(secondary) ? secondary : this.cursorWorld.y;
      this.commitDraftPoint({ x: primary, y });
      this.logCommand(`DYN (${primary.toFixed(2)}, ${y.toFixed(2)})`, 'cmd');
      return;
    }

    if (dyn.mode === 'polar' && this.draftPoints.length > 0) {
      const anchor = this.draftPoints[this.draftPoints.length - 1];
      const liveAngleRad = Math.atan2(this.cursorWorld.y - anchor.y, this.cursorWorld.x - anchor.x);
      const rad = secondary !== undefined && Number.isFinite(secondary) ? (secondary * Math.PI) / 180 : liveAngleRad;
      const pt = { x: anchor.x + Math.cos(rad) * primary, y: anchor.y + Math.sin(rad) * primary };
      this.commitDraftPoint(pt);
      this.logCommand(`DYN @${primary.toFixed(2)}<${((rad * 180) / Math.PI).toFixed(1)}°`, 'cmd');
      return;
    }

    if (dyn.mode === 'rect' && this.draftPoints.length === 1) {
      const anchor = this.draftPoints[0];
      const sx = this.cursorWorld.x >= anchor.x ? 1 : -1;
      const sy = this.cursorWorld.y >= anchor.y ? 1 : -1;
      const w = Math.abs(primary);
      const h = secondary !== undefined && Number.isFinite(secondary) ? Math.abs(secondary) : w;
      this.commitDraftPoint({ x: anchor.x + sx * w, y: anchor.y + sy * h });
      this.logCommand(`DYN Rect ${w.toFixed(2)} × ${h.toFixed(2)}`, 'cmd');
      return;
    }

    if (dyn.mode === 'radius' && this.draftPoints.length === 1 && primary > 0) {
      const c = this.draftPoints[0];
      const ang = Math.atan2(this.cursorWorld.y - c.y, this.cursorWorld.x - c.x);
      this.commitDraftPoint({ x: c.x + Math.cos(ang) * primary, y: c.y + Math.sin(ang) * primary });
      this.logCommand(`DYN R=${primary.toFixed(2)}`, 'cmd');
      return;
    }

    if (dyn.mode === 'angle' && this.tool === 'rotate' && this.draftPoints.length === 1) {
      this.applyRotateSelected(this.draftPoints[0], (primary * Math.PI) / 180);
      this.logCommand(`ROTATE ${primary.toFixed(1)}°`, 'cmd');
      return;
    }

    if (dyn.mode === 'factor' && this.tool === 'scale' && this.draftPoints.length >= 1 && primary > 0) {
      this.applyScaleSelected(this.draftPoints[0], primary);
      this.logCommand(`SCALE ×${primary.toFixed(2)}`, 'cmd');
      return;
    }

    if (dyn.mode === 'distance' && this.tool === 'offset' && this.offsetSourceId !== null && primary > 0) {
      this.applyOffsetEntity(this.offsetSourceId, { x: this.cursorWorld.x, y: this.cursorWorld.y }, primary);
      this.logCommand(`OFFSET ${primary.toFixed(2)}`, 'cmd');
    }
  }

  placeTextAt(worldX: number, worldY: number, text: string, height: number) {
    if (this.readOnly || !text.trim()) return;
    this.pushUndo();
    const layer = this.getLayerById(this.activeLayerId);
    const entity: CadSceneEntityDto = {
      id: this.nextLocalId--,
      kind: 'text',
      layerId: this.activeLayerId,
      name: `Text-${Math.abs(this.nextLocalId)}`,
      colorHex: layer.colorHex,
      useLayerColor: true,
      lineWeight: layer.lineWeight,
      lineType: 'continuous',
      isVisible: true,
      isLocked: false,
      x: worldX,
      y: worldY,
      text: text.trim(),
      textHeight: Math.max(1, height || 10),
      rotation: 0,
    };
    this.entities.push(entity);
    this.selectedIds = new Set([entity.id]);
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  deleteSelected() {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    this.entities = this.entities.filter((e) => !this.selectedIds.has(e.id));
    this.selectedIds.clear();
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  duplicateSelected() {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    const offset = Math.max(10, Math.round(40 / this.zoom));
    const added: number[] = [];
    for (const id of this.selectedIds) {
      const src = this.entities.find((e) => e.id === id);
      if (!src) continue;
      const copy = translateEntityCopy(src, offset, -offset);
      copy.id = this.nextLocalId--;
      this.entities.push(copy);
      added.push(copy.id);
    }
    this.selectedIds = new Set(added);
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  undo() {
    if (this.readOnly || this.undoStack.length === 0) return;
    this.redoStack.push({
      entities: structuredClone(this.entities),
      layers: structuredClone(this.layers),
    });
    const prev = this.undoStack.pop()!;
    this.entities = prev.entities;
    this.layers = prev.layers;
    this.selectedIds.clear();
    this.draftPoints = [];
    this.offsetSourceId = null;
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  redo() {
    if (this.readOnly || this.redoStack.length === 0) return;
    this.undoStack.push({
      entities: structuredClone(this.entities),
      layers: structuredClone(this.layers),
    });
    const next = this.redoStack.pop()!;
    this.entities = next.entities;
    this.layers = next.layers;
    this.selectedIds.clear();
    this.draftPoints = [];
    this.offsetSourceId = null;
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  zoomByFactor(factor: number, anchorScreenX?: number, anchorScreenY?: number) {
    const sx = anchorScreenX ?? this.cssWidth * 0.5;
    const sy = anchorScreenY ?? this.cssHeight * 0.5;
    const wx = (sx - this.panX) / this.zoom;
    const wy = (this.panY - sy) / this.zoom;
    const nextZoom = Math.min(Math.max(this.zoom * factor, 0.005), 500);
    this.zoom = nextZoom;
    this.panX = sx - wx * nextZoom;
    this.panY = sy + wy * nextZoom;
    this.emitStatus();
    this.requestRedraw();
  }

  zoomToFit(explicitBounds?: CadSceneBoundsDto) {
    let minX = Infinity;
    let minY = Infinity;
    let maxX = -Infinity;
    let maxY = -Infinity;

    if (explicitBounds && explicitBounds.maxX > explicitBounds.minX && explicitBounds.maxY > explicitBounds.minY) {
      minX = explicitBounds.minX;
      minY = explicitBounds.minY;
      maxX = explicitBounds.maxX;
      maxY = explicitBounds.maxY;
    } else {
      for (const entity of this.entities) {
        const layer = this.getLayerById(entity.layerId);
        if (!this.isLayerRenderable(layer) || entity.isVisible === false) continue;
        const b = this.computeEntityBounds(entity);
        if (!b) continue;
        minX = Math.min(minX, b.minX);
        minY = Math.min(minY, b.minY);
        maxX = Math.max(maxX, b.maxX);
        maxY = Math.max(maxY, b.maxY);
      }
    }

    if (!Number.isFinite(minX)) {
      minX = -120;
      minY = -80;
      maxX = 120;
      maxY = 80;
    }

    const spanX = Math.max(maxX - minX, 20);
    const spanY = Math.max(maxY - minY, 20);
    const margin = 0.8;
    this.zoom = Math.min(Math.max(Math.min((this.cssWidth * margin) / spanX, (this.cssHeight * margin) / spanY), 0.01), 200);
    const cx = (minX + maxX) * 0.5;
    const cy = (minY + maxY) * 0.5;
    this.panX = this.cssWidth * 0.5 - cx * this.zoom;
    this.panY = this.cssHeight * 0.5 + cy * this.zoom;
    this.emitStatus();
    this.requestRedraw();
  }

  executeCommand(rawInput: string) {
    const input = rawInput.trim();
    if (!input) return;
    this.callbacks.onCommandLog?.({ text: `> ${input}`, kind: 'cmd' });
    const upper = input.toUpperCase();

    const shortcuts: Record<string, CadTool> = {
      V: 'select',
      SEL: 'select',
      SELECT: 'select',
      L: 'line',
      LINE: 'line',
      P: 'polyline',
      PL: 'polyline',
      POLYLINE: 'polyline',
      SPL: 'spline',
      SPLINE: 'spline',
      R: 'rectangle',
      REC: 'rectangle',
      RECT: 'rectangle',
      RECTANGLE: 'rectangle',
      C: 'circle',
      CIRCLE: 'circle',
      A: 'arc',
      ARC: 'arc',
      E: 'ellipse',
      EL: 'ellipse',
      ELLIPSE: 'ellipse',
      POL: 'polygon',
      POLYGON: 'polygon',
      H: 'hatch',
      HATCH: 'hatch',
      T: 'text',
      DT: 'text',
      TEXT: 'text',
      D: 'dimension',
      DLI: 'dimension',
      DAL: 'dimension',
      DIM: 'dimension',
      DIMENSION: 'dimension',
      DRA: 'dimradius',
      DIMRADIUS: 'dimradius',
      DDI: 'dimdiameter',
      DIMDIAMETER: 'dimdiameter',
      DAN: 'dimangular',
      DIMANGULAR: 'dimangular',
      I: 'measure',
      DI: 'measure',
      DIST: 'measure',
      MEASURE: 'measure',
      AA: 'area',
      AREA: 'area',
      M: 'move',
      MOVE: 'move',
      CO: 'copy',
      CP: 'copy',
      COPY: 'copy',
      RO: 'rotate',
      ROTATE: 'rotate',
      MI: 'mirror',
      MIRROR: 'mirror',
      O: 'offset',
      OFFSET: 'offset',
      SC: 'scale',
      SCALE: 'scale',
      TR: 'trim',
      TRIM: 'trim',
      EX: 'extend',
      EXTEND: 'extend',
      F: 'fillet',
      FILLET: 'fillet',
      CHA: 'chamfer',
      CHAMFER: 'chamfer',
      MA: 'matchprop',
      MATCHPROP: 'matchprop',
      CM: 'comment',
      COMMENT: 'comment',
    };

    // Inline radius/distance config while inside fillet / chamfer / polygon
    const filletRadiusMatch = upper.match(/^R\s+(\d+(?:\.\d+)?)$/);
    if (filletRadiusMatch && this.tool === 'fillet') {
      this.filletRadius = Math.max(0, Number(filletRadiusMatch[1]));
      this.logCommand(`FILLET radius set to ${this.filletRadius}. Pick 2 lines.`, 'info');
      return;
    }
    const chamferDistMatch = upper.match(/^D\s+(\d+(?:\.\d+)?)$/);
    if (chamferDistMatch && this.tool === 'chamfer') {
      this.chamferDist = Math.max(0, Number(chamferDistMatch[1]));
      this.logCommand(`CHAMFER distance set to ${this.chamferDist}. Pick 2 lines.`, 'info');
      return;
    }

    if (upper === 'C' && this.tool === 'polyline' && this.draftPoints.length >= 3) {
      this.commitPolyline(true);
      this.logCommand('Closed polyline.', 'info');
      return;
    }
    if (upper === 'C' && this.tool === 'spline' && this.draftPoints.length >= 3) {
      this.commitSpline(true);
      this.logCommand('Closed spline.', 'info');
      return;
    }
    if (upper in shortcuts) {
      this.setTool(shortcuts[upper]);
      return;
    }
    if (upper === 'B' || upper === 'BLOCK' || upper === 'IN' || upper === 'INSERT') {
      this.lastCommand = upper === 'IN' || upper === 'INSERT' ? 'INSERT' : 'BLOCK';
      this.callbacks.onOpenBlockLibrary?.();
      return;
    }
    if (upper === 'AI' || upper === 'COPILOT') {
      this.callbacks.onOpenAiPanel?.();
      return;
    }
    if (upper === 'POLAR' || upper === 'F10') {
      this.setPolarEnabled(!this.polarEnabled);
      this.logCommand(`Polar Tracking ${this.polarEnabled ? `ON (${this.polarIncrementDeg}°)` : 'OFF'}.`, 'info');
      return;
    }
    if (upper === 'X' || upper === 'EXPLODE') {
      this.lastCommand = 'EXPLODE';
      this.explodeSelected();
      return;
    }
    if (upper === 'J' || upper === 'JOIN') {
      this.lastCommand = 'JOIN';
      this.joinSelected();
      return;
    }
    if (upper === 'AR' || upper === 'ARRAY') {
      this.lastCommand = 'ARRAY';
      if (this.selectedIds.size === 0) {
        this.logCommand('ARRAY: Select at least one entity first.', 'warn');
      } else {
        this.callbacks.onOpenArrayModal?.();
      }
      return;
    }
    if (upper === 'LA' || upper === 'LAYER') {
      this.callbacks.onOpenLayerManager?.();
      return;
    }
    if (upper === 'LI' || upper === 'LAYISO') {
      this.isolateLayer();
      return;
    }
    if (upper === 'LU' || upper === 'LAYUNISO') {
      this.unisolateLayers();
      return;
    }
    if (upper === 'ALL' || upper === 'SELECTALL') {
      this.selectAll();
      return;
    }
    if (upper === 'DYN' || upper === 'DYNMODE') {
      this.setDynamicInputEnabled(!this.dynamicInputEnabled);
      this.logCommand(`Dynamic Input ${this.dynamicInputEnabled ? 'ON' : 'OFF'}.`, 'info');
      return;
    }
    if (upper === 'ORTHO' || upper === 'F8') {
      this.setOrthoEnabled(!this.orthoEnabled);
      this.logCommand(`Ortho ${this.orthoEnabled ? 'ON' : 'OFF'}.`, 'info');
      return;
    }
    if (upper === 'OS' || upper === 'OSNAP' || upper === 'SNAP') {
      this.setSnapEnabled(!this.snapEnabled);
      this.logCommand(`Object Snap ${this.snapEnabled ? 'ON' : 'OFF'}.`, 'info');
      return;
    }
    if (upper === 'GR' || upper === 'GRID') {
      this.setGridVisible(!this.showGrid);
      this.logCommand(`Grid ${this.showGrid ? 'ON' : 'OFF'}.`, 'info');
      return;
    }
    if (upper === 'FIT' || upper === 'Z' || upper === 'ZE' || upper === 'ZOOM') {
      this.zoomToFit();
      this.logCommand('Zoomed to fit extents.', 'info');
      return;
    }
    if (upper === 'UNDO' || upper === 'U') {
      this.undo();
      return;
    }
    if (upper === 'REDO') {
      this.redo();
      return;
    }
    if (upper === 'DEL' || upper === 'DELETE' || upper === 'ERASE') {
      this.deleteSelected();
      return;
    }

    // Numeric parameter shortcuts for active tools
    const singleNum = Number(input);
    if (Number.isFinite(singleNum)) {
      if (this.tool === 'polygon' && this.draftPoints.length === 0 && singleNum >= 3 && singleNum <= 64) {
        this.polygonSides = Math.round(singleNum);
        this.logCommand(`POLYGON sides set to ${this.polygonSides}. Specify center point.`, 'info');
        return;
      }
      if (this.tool === 'polygon' && this.draftPoints.length === 1 && singleNum > 0) {
        const c = this.draftPoints[0];
        this.commitDraftPoint({ x: c.x + singleNum, y: c.y });
        this.logCommand(`Polygon (${this.polygonSides} sides, R=${singleNum})`, 'info');
        return;
      }
      if (this.tool === 'fillet' && singleNum >= 0) {
        this.filletRadius = singleNum;
        this.logCommand(`FILLET radius = ${singleNum}. Click two lines.`, 'info');
        return;
      }
      if (this.tool === 'chamfer' && singleNum >= 0) {
        this.chamferDist = singleNum;
        this.logCommand(`CHAMFER distance = ${singleNum}. Click two lines.`, 'info');
        return;
      }
      if (this.tool === 'circle' && this.draftPoints.length === 1 && singleNum > 0) {
        const c = this.draftPoints[0];
        this.commitDraftPoint({ x: c.x + singleNum, y: c.y });
        this.logCommand(`Circle radius ${singleNum}`, 'info');
        return;
      }
      if (this.tool === 'rotate' && this.draftPoints.length === 1) {
        const rad = (singleNum * Math.PI) / 180;
        this.applyRotateSelected(this.draftPoints[0], rad);
        this.logCommand(`Rotated ${singleNum}°`, 'info');
        return;
      }
      if (this.tool === 'scale' && this.draftPoints.length === 1 && singleNum > 0) {
        this.applyScaleSelected(this.draftPoints[0], singleNum);
        this.logCommand(`Scaled ×${singleNum}`, 'info');
        return;
      }
      if (this.tool === 'offset' && this.offsetSourceId !== null && singleNum > 0) {
        this.applyOffsetEntity(this.offsetSourceId, { x: this.cursorWorld.x, y: this.cursorWorld.y }, singleNum);
        this.logCommand(`Offset by ${singleNum}`, 'info');
        return;
      }
    }

    // Parse coordinate inputs: "100,50", "@50,0", "@80<45"
    const polar = input.match(/^@\s*(-?\d+(?:\.\d+)?)\s*<\s*(-?\d+(?:\.\d+)?)$/);
    if (polar) {
      const dist = Number(polar[1]);
      const deg = Number(polar[2]);
      const base = this.draftPoints[this.draftPoints.length - 1] ?? { x: 0, y: 0 };
      const rad = (deg * Math.PI) / 180;
      this.commitDraftPoint({ x: base.x + Math.cos(rad) * dist, y: base.y + Math.sin(rad) * dist });
      this.logCommand(`Point @${dist}<${deg}°`, 'info');
      return;
    }
    const rel = input.match(/^@\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)$/);
    if (rel) {
      const base = this.draftPoints[this.draftPoints.length - 1] ?? { x: 0, y: 0 };
      this.commitDraftPoint({ x: base.x + Number(rel[1]), y: base.y + Number(rel[2]) });
      this.logCommand(`Relative point @${rel[1]},${rel[2]}`, 'info');
      return;
    }
    const abs = input.match(/^(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)$/);
    if (abs) {
      this.commitDraftPoint({ x: Number(abs[1]), y: Number(abs[2]) });
      this.logCommand(`Point (${abs[1]}, ${abs[2]})`, 'info');
      return;
    }

    this.logCommand(`Unknown command: ${input}`, 'warn');
  }

  dispose() {
    if (this.rafId !== null) cancelAnimationFrame(this.rafId);
    this.resizeObserver.disconnect();
    this.unbindEvents();
  }

  // --- Coordinate transforms ---

  worldToScreen(wx: number, wy: number): { x: number; y: number } {
    return {
      x: wx * this.zoom + this.panX,
      y: -wy * this.zoom + this.panY,
    };
  }

  screenToWorld(sx: number, sy: number): { x: number; y: number } {
    return {
      x: (sx - this.panX) / this.zoom,
      y: (this.panY - sy) / this.zoom,
    };
  }

  // --- Event binding ---

  private handleResize() {
    const rect = this.canvas.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return;
    this.cssWidth = rect.width;
    this.cssHeight = rect.height;
    this.dpr = window.devicePixelRatio || 1;
    const pw = Math.round(this.cssWidth * this.dpr);
    const ph = Math.round(this.cssHeight * this.dpr);
    if (this.canvas.width !== pw || this.canvas.height !== ph) {
      this.canvas.width = pw;
      this.canvas.height = ph;
    }
    this.requestRedraw();
  }

  private onMouseDown = (e: MouseEvent) => {
    const pos = this.getLocalScreenPos(e);

    // Middle button or Space+Left -> Pan
    if (e.button === 1 || (e.button === 0 && this.spaceHeld)) {
      e.preventDefault();
      this.isPanning = true;
      this.panStartScreen = { ...pos };
      this.panStartOrigin = { x: this.panX, y: this.panY };
      this.canvas.style.cursor = 'grabbing';
      return;
    }

    // Right click is handled in onContextMenu (opens CAD context menu!)
    if (e.button === 2) {
      e.preventDefault();
      return;
    }

    if (e.button !== 0) return;

    // Check if clicking an existing comment pin first
    const hitCommentId = this.hitTestCommentPin(pos.x, pos.y);
    if (hitCommentId && this.tool === 'select') {
      this.focusedCommentId = hitCommentId;
      this.callbacks.onCommentPinClicked?.(hitCommentId);
      this.requestRedraw();
      return;
    }

    const world = this.resolveCursorWorld(pos.x, pos.y);
    this.cursorWorld = world;

    if (this.tool === 'trim' && !this.readOnly) {
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        const target = this.entities.find((item) => item.id === hitId);
        if (target && !this.isEntityLocked(target)) {
          const visibleEntities = this.entities.filter((e) => this.isLayerRenderable(this.getLayerById(e.layerId)));
          const trimmed = trimEntityAtPoint(target, visibleEntities, world, () => this.nextLocalId--);
          if (trimmed !== null) {
            this.pushUndo();
            this.entities = this.entities.filter((item) => item.id !== hitId);
            this.entities.push(...trimmed);
            this.dirty = true;
            this.logCommand('TRIM: Trimmed segment.', 'info');
            this.emitAll();
            this.requestRedraw();
          } else {
            this.logCommand('TRIM: No cutting intersection found on clicked entity.', 'warn');
          }
        }
      }
      return;
    }

    if (this.tool === 'extend' && !this.readOnly) {
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        const target = this.entities.find((item) => item.id === hitId);
        if (target && !this.isEntityLocked(target)) {
          const visibleEntities = this.entities.filter((e) => this.isLayerRenderable(this.getLayerById(e.layerId)));
          const extended = extendEntityAtPoint(target, visibleEntities, world);
          if (extended) {
            this.pushUndo();
            const idx = this.entities.findIndex((item) => item.id === hitId);
            if (idx >= 0) this.entities[idx] = extended;
            this.dirty = true;
            this.logCommand('EXTEND: Extended line to boundary.', 'info');
            this.emitAll();
            this.requestRedraw();
          } else {
            this.logCommand('EXTEND: No boundary edge in extension direction.', 'warn');
          }
        }
      }
      return;
    }

    if ((this.tool === 'fillet' || this.tool === 'chamfer') && !this.readOnly) {
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        const picked = this.entities.find((item) => item.id === hitId);
        if (!picked || picked.kind !== 'line' || this.isEntityLocked(picked)) {
          this.logCommand(`${this.tool.toUpperCase()}: Pick an unlocked line entity.`, 'warn');
          return;
        }
        if (this.firstPickEntityId === null || this.firstPickEntityId === hitId) {
          this.firstPickEntityId = hitId;
          this.selectedIds = new Set([hitId]);
          this.emitSelection();
          this.logCommand(`${this.tool.toUpperCase()}: Pick second line.`, 'info');
          this.requestRedraw();
        } else {
          const lineA = this.entities.find((item) => item.id === this.firstPickEntityId);
          if (lineA) {
            const layer = this.getLayerById(lineA.layerId);
            if (this.tool === 'fillet') {
              const res = filletTwoLines(lineA, picked, this.filletRadius, layer, () => this.nextLocalId--);
              if (res) {
                this.pushUndo();
                this.entities = this.entities.map((item) =>
                  item.id === lineA.id ? res.updatedA : item.id === picked.id ? res.updatedB : item,
                );
                if (res.arc) this.entities.push(res.arc);
                this.dirty = true;
                this.logCommand(`FILLET: Created R=${this.filletRadius} corner.`, 'info');
                this.emitAll();
              } else {
                this.logCommand('FILLET: Radius too large or lines are parallel.', 'warn');
              }
            } else {
              const res = chamferTwoLines(lineA, picked, this.chamferDist, this.chamferDist, layer, () => this.nextLocalId--);
              if (res) {
                this.pushUndo();
                this.entities = this.entities.map((item) =>
                  item.id === lineA.id ? res.updatedA : item.id === picked.id ? res.updatedB : item,
                );
                if (res.bevel) this.entities.push(res.bevel);
                this.dirty = true;
                this.logCommand(`CHAMFER: Created D=${this.chamferDist} bevel.`, 'info');
                this.emitAll();
              } else {
                this.logCommand('CHAMFER: Distance too large or lines are parallel.', 'warn');
              }
            }
          }
          this.firstPickEntityId = null;
          this.selectedIds.clear();
          this.emitSelection();
          this.requestRedraw();
        }
      }
      return;
    }

    if (this.tool === 'matchprop' && !this.readOnly) {
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        const ent = this.entities.find((item) => item.id === hitId);
        if (!ent) return;
        if (!this.matchSourceEntity) {
          this.matchSourceEntity = structuredClone(ent);
          this.selectedIds = new Set([ent.id]);
          this.emitSelection();
          this.logCommand('MATCHPROP: Now click target entities to apply style (Esc to finish).', 'info');
        } else if (!this.isEntityLocked(ent)) {
          this.pushUndo();
          const idx = this.entities.findIndex((item) => item.id === hitId);
          if (idx >= 0) {
            this.entities[idx] = {
              ...this.entities[idx],
              layerId: this.matchSourceEntity.layerId,
              colorHex: this.matchSourceEntity.colorHex,
              useLayerColor: this.matchSourceEntity.useLayerColor,
              lineType: this.matchSourceEntity.lineType,
              lineWeight: this.matchSourceEntity.lineWeight,
            };
          }
          this.dirty = true;
          this.logCommand('MATCHPROP: Applied properties to target entity.', 'info');
          this.emitAll();
        }
        this.requestRedraw();
      }
      return;
    }

    if (this.tool === 'hatch' && !this.readOnly) {
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        const target = this.entities.find((item) => item.id === hitId);
        if (target && !this.isEntityLocked(target) && (target.kind === 'circle' || target.kind === 'rectangle' || target.kind === 'ellipse' || target.kind === 'polyline' || target.kind === 'spline')) {
          this.pushUndo();
          const idx = this.entities.findIndex((item) => item.id === hitId);
          if (idx >= 0) {
            const next: CadSceneEntityDto = {
              ...this.entities[idx],
              fillPattern: this.activeHatchPattern,
              fillOpacity: this.activeHatchPattern === 'solid' ? 0.24 : 0.45,
              fillColorHex: this.entities[idx].fillColorHex || this.resolveEntityColor(this.entities[idx], this.getLayerById(this.entities[idx].layerId)),
              closed: target.kind === 'polyline' || target.kind === 'spline' ? true : this.entities[idx].closed,
            };
            this.entities[idx] = next;
            this.selectedIds = new Set([hitId]);
            this.dirty = true;
            this.callbacks.onLocalScenePatch?.('upsert', [structuredClone(next)], null, null);
            this.logCommand(`HATCH: Applied "${this.activeHatchPattern}" fill to ${target.kind}.`, 'info');
            this.emitAll();
            this.requestRedraw();
          }
        } else {
          this.logCommand('HATCH: Click an unlocked closed shape (circle, rectangle, ellipse, polyline, spline).', 'warn');
        }
      }
      return;
    }

    if ((this.tool === 'dimradius' || this.tool === 'dimdiameter') && !this.readOnly) {
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        const target = this.entities.find((item) => item.id === hitId);
        if (target && (target.kind === 'circle' || target.kind === 'arc') && target.cx !== undefined && target.cy !== undefined && target.radius !== undefined) {
          const ang = Math.atan2(world.y - target.cy, world.x - target.cx);
          const rimX = target.cx + Math.cos(ang) * target.radius;
          const rimY = target.cy + Math.sin(ang) * target.radius;
          const isDia = this.tool === 'dimdiameter';
          const oppX = isDia ? target.cx - Math.cos(ang) * target.radius : target.cx;
          const oppY = isDia ? target.cy - Math.sin(ang) * target.radius : target.cy;
          const val = isDia ? target.radius * 2 : target.radius;
          const label = isDia ? `Ø ${val.toFixed(2)}` : `R ${val.toFixed(2)}`;
          const layer = this.getLayerById(this.activeLayerId);
          this.pushUndo();
          const dimEnt: CadSceneEntityDto = {
            id: this.nextLocalId--,
            kind: 'dimension',
            layerId: this.activeLayerId,
            name: `${isDia ? 'Dia' : 'Rad'}Dim-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: 0.18,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            dimKind: isDia ? 'diameter' : 'radius',
            x1: oppX,
            y1: oppY,
            x2: rimX,
            y2: rimY,
            px: target.cx + Math.cos(ang) * (target.radius + 14 / Math.max(0.25, this.zoom)),
            py: target.cy + Math.sin(ang) * (target.radius + 14 / Math.max(0.25, this.zoom)),
            measurement: val,
            displayText: label,
            textHeight: Math.max(2.5, Math.min(16, target.radius * 0.16)),
          };
          this.entities.push(dimEnt);
          this.selectedIds = new Set([dimEnt.id]);
          this.dirty = true;
          this.callbacks.onLocalScenePatch?.('upsert', [structuredClone(dimEnt)], null, null);
          this.logCommand(`${isDia ? 'DIMDIAMETER' : 'DIMRADIUS'}: Created ${label}.`, 'info');
          this.emitAll();
          this.requestRedraw();
        } else {
          this.logCommand(`${this.tool.toUpperCase()}: Click a circle or arc.`, 'warn');
        }
      }
      return;
    }

    if (this.tool === 'area') {
      this.measurePoints.push({ x: world.x, y: world.y });
      this.updateAreaSummary();
      this.emitStatus();
      this.requestRedraw();
      return;
    }

    if (this.tool === 'comment') {
      this.callbacks.onRequestCommentPlacement?.(world.x, world.y);
      this.setTool('select');
      return;
    }

    if (this.tool === 'measure') {
      if (this.measurePoints.length === 0 || this.measurePoints.length >= 2) {
        this.measurePoints = [{ x: world.x, y: world.y }];
        this.measureSummary = null;
      } else {
        this.measurePoints.push({ x: world.x, y: world.y });
        const a = this.measurePoints[0];
        const b = this.measurePoints[1];
        const dx = b.x - a.x;
        const dy = b.y - a.y;
        const dist = Math.hypot(dx, dy);
        const angle = (Math.atan2(dy, dx) * 180) / Math.PI;
        this.measureSummary = `L = ${dist.toFixed(2)}  ΔX = ${dx.toFixed(2)}  ΔY = ${dy.toFixed(2)}  ∠ = ${angle.toFixed(1)}°`;
      }
      this.emitStatus();
      this.requestRedraw();
      return;
    }

    if (this.tool === 'offset') {
      if (this.offsetSourceId === null) {
        const hit = this.hitTestEntity(pos.x, pos.y);
        if (hit !== null) {
          this.offsetSourceId = hit;
          this.selectedIds = new Set([hit]);
          this.emitSelection();
          this.callbacks.onCommandMessage?.('OFFSET: Click offset side/distance or type numeric distance');
          this.requestRedraw();
        }
      } else {
        this.applyOffsetEntity(this.offsetSourceId, { x: world.x, y: world.y });
      }
      return;
    }

    if (this.tool === 'select') {
      // 1. Check interactive grip handles on currently selected entities first!
      if (!this.readOnly && this.selectedIds.size > 0) {
        const gripHit = this.hitTestGripHandle(pos.x, pos.y);
        if (gripHit) {
          this.activeGripDrag = gripHit;
          this.canvas.style.cursor = 'move';
          return;
        }
      }

      // 2. Otherwise normal entity hit-test / selection / marquee
      const hitId = this.hitTestEntity(pos.x, pos.y);
      if (hitId !== null) {
        if (e.shiftKey) {
          if (this.selectedIds.has(hitId)) this.selectedIds.delete(hitId);
          else this.selectedIds.add(hitId);
        } else if (!this.selectedIds.has(hitId)) {
          this.selectedIds = new Set([hitId]);
        }
        this.emitSelection();
        if (!this.readOnly) {
          this.isDraggingSelection = true;
          this.dragStartWorld = { x: world.x, y: world.y };
          this.dragSnapshot = new Map();
          for (const sid of this.selectedIds) {
            const ent = this.entities.find((item) => item.id === sid);
            if (ent && !this.isEntityLocked(ent)) {
              this.dragSnapshot.set(sid, structuredClone(ent));
            }
          }
        }
      } else {
        if (!e.shiftKey) {
          this.selectedIds.clear();
          this.emitSelection();
        }
        this.marqueeStartScreen = { ...pos };
        this.marqueeCurrentScreen = { ...pos };
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'text') {
      if (!this.readOnly) {
        this.callbacks.onRequestTextPlacement?.(world.x, world.y);
      }
      return;
    }

    this.commitDraftPoint({ x: world.x, y: world.y });
  };

  private onMouseMove = (e: MouseEvent) => {
    const pos = this.getLocalScreenPos(e);
    this.cursorScreen = pos;
    this.cursorInside = pos.x >= 0 && pos.y >= 0 && pos.x <= this.cssWidth && pos.y <= this.cssHeight;
    this.shiftHeld = e.shiftKey;

    if (this.isPanning) {
      this.panX = this.panStartOrigin.x + (pos.x - this.panStartScreen.x);
      this.panY = this.panStartOrigin.y + (pos.y - this.panStartScreen.y);
      this.emitStatus();
      this.requestRedraw();
      return;
    }

    const world = this.resolveCursorWorld(pos.x, pos.y);
    this.cursorWorld = world;

    if (this.activeGripDrag) {
      const idx = this.entities.findIndex((ent) => ent.id === this.activeGripDrag!.entityId);
      if (idx >= 0) {
        this.entities[idx] = applyEntityGripDrag(
          this.activeGripDrag.original,
          this.activeGripDrag.gripIndex,
          world.x,
          world.y,
        );
      }
      this.emitStatus();
      this.requestRedraw();
      return;
    }

    if (this.isDraggingSelection && this.dragSnapshot && this.dragSnapshot.size > 0) {
      let dx = world.x - this.dragStartWorld.x;
      let dy = world.y - this.dragStartWorld.y;
      if (this.orthoEnabled || e.shiftKey) {
        if (Math.abs(dx) >= Math.abs(dy)) dy = 0;
        else dx = 0;
      }
      for (const [id, orig] of this.dragSnapshot.entries()) {
        const idx = this.entities.findIndex((ent) => ent.id === id);
        if (idx >= 0) {
          this.entities[idx] = translateEntityCopy(orig, dx, dy);
        }
      }
      this.requestRedraw();
      return;
    }

    if (this.marqueeStartScreen) {
      this.marqueeCurrentScreen = { ...pos };
      this.requestRedraw();
      return;
    }

    if (this.tool === 'select') {
      const gripHover = !this.readOnly && this.selectedIds.size > 0 ? this.hitTestGripHandle(pos.x, pos.y) : null;
      this.canvas.style.cursor = gripHover ? 'pointer' : 'default';
      const hit = this.hitTestEntity(pos.x, pos.y);
      if (hit !== this.hoveredId) {
        this.hoveredId = hit;
      }
    } else {
      this.hoveredId = null;
    }

    const now = performance.now();
    if (now - this.lastCursorBroadcast > 75) {
      this.lastCursorBroadcast = now;
      this.callbacks.onCursorWorldMoved?.(world.x, world.y, this.tool);
    }

    this.emitDynamicInput();
    this.emitStatus();
    this.requestRedraw();
  };

  private onMouseLeave = () => {
    this.cursorInside = false;
    this.emitDynamicInput();
  };

  private onMouseUp = (e: MouseEvent) => {
    if (this.isPanning) {
      this.isPanning = false;
      this.canvas.style.cursor = this.tool === 'select' ? 'default' : 'crosshair';
      return;
    }

    if (this.activeGripDrag) {
      const { entityId, original } = this.activeGripDrag;
      const beforeEntities = this.entities.map((ent) => (ent.id === entityId ? original : structuredClone(ent)));
      this.undoStack.push({ entities: beforeEntities, layers: structuredClone(this.layers) });
      if (this.undoStack.length > 60) this.undoStack.shift();
      this.redoStack = [];
      this.activeGripDrag = null;
      this.canvas.style.cursor = 'default';
      this.dirty = true;
      this.emitAll();
      this.requestRedraw();
      return;
    }

    if (this.isDraggingSelection && this.dragSnapshot) {
      const pos = this.getLocalScreenPos(e);
      const world = this.resolveCursorWorld(pos.x, pos.y);
      const moved = Math.hypot(world.x - this.dragStartWorld.x, world.y - this.dragStartWorld.y) > 1e-4;
      if (moved) {
        const beforeEntities = this.entities.map((ent) => this.dragSnapshot?.get(ent.id) ?? structuredClone(ent));
        this.undoStack.push({ entities: beforeEntities, layers: structuredClone(this.layers) });
        if (this.undoStack.length > 60) this.undoStack.shift();
        this.redoStack = [];
        this.dirty = true;
        this.emitAll();
      }
      this.isDraggingSelection = false;
      this.dragSnapshot = null;
      this.requestRedraw();
      return;
    }

    if (this.marqueeStartScreen && this.marqueeCurrentScreen) {
      const x0 = this.marqueeStartScreen.x;
      const y0 = this.marqueeStartScreen.y;
      const x1 = this.marqueeCurrentScreen.x;
      const y1 = this.marqueeCurrentScreen.y;
      if (Math.hypot(x1 - x0, y1 - y0) > 6) {
        const crossing = x1 < x0;
        const wA = this.screenToWorld(Math.min(x0, x1), Math.max(y0, y1));
        const wB = this.screenToWorld(Math.max(x0, x1), Math.min(y0, y1));
        for (const entity of this.entities) {
          const layer = this.getLayerById(entity.layerId);
          if (!layer.isVisible || entity.isVisible === false) continue;
          const b = this.computeEntityBounds(entity);
          if (!b) continue;
          const inside = b.minX >= wA.x && b.maxX <= wB.x && b.minY >= wA.y && b.maxY <= wB.y;
          const overlaps = b.maxX >= wA.x && b.minX <= wB.x && b.maxY >= wA.y && b.minY <= wB.y;
          if (crossing ? overlaps : inside) {
            this.selectedIds.add(entity.id);
          }
        }
        this.emitSelection();
      }
      this.marqueeStartScreen = null;
      this.marqueeCurrentScreen = null;
      this.requestRedraw();
    }
  };

  private onTouchStart = (e: TouchEvent) => {
    const rect = this.canvas.getBoundingClientRect();
    if (e.touches.length === 1) {
      this.activeTouchMode = 'pan';
      this.touchStartPos = { x: e.touches[0].clientX - rect.left, y: e.touches[0].clientY - rect.top };
      this.touchStartOrigin = { x: this.panX, y: this.panY };
    } else if (e.touches.length === 2) {
      e.preventDefault();
      this.activeTouchMode = 'pinch';
      const t0 = e.touches[0];
      const t1 = e.touches[1];
      this.pinchStartDist = Math.max(10, Math.hypot(t1.clientX - t0.clientX, t1.clientY - t0.clientY));
      this.pinchStartZoom = this.zoom;
      const midX = (t0.clientX + t1.clientX) * 0.5 - rect.left;
      const midY = (t0.clientY + t1.clientY) * 0.5 - rect.top;
      this.pinchWorldCenter = this.screenToWorld(midX, midY);
    }
  };

  private onTouchMove = (e: TouchEvent) => {
    const rect = this.canvas.getBoundingClientRect();
    if (this.activeTouchMode === 'pan' && e.touches.length === 1) {
      e.preventDefault();
      const x = e.touches[0].clientX - rect.left;
      const y = e.touches[0].clientY - rect.top;
      this.panX = this.touchStartOrigin.x + (x - this.touchStartPos.x);
      this.panY = this.touchStartOrigin.y + (y - this.touchStartPos.y);
      this.emitStatus();
      this.requestRedraw();
    } else if (this.activeTouchMode === 'pinch' && e.touches.length === 2) {
      e.preventDefault();
      const t0 = e.touches[0];
      const t1 = e.touches[1];
      const dist = Math.max(10, Math.hypot(t1.clientX - t0.clientX, t1.clientY - t0.clientY));
      const midX = (t0.clientX + t1.clientX) * 0.5 - rect.left;
      const midY = (t0.clientY + t1.clientY) * 0.5 - rect.top;
      this.zoom = Math.min(Math.max(this.pinchStartZoom * (dist / this.pinchStartDist), 0.005), 500);
      this.panX = midX - this.pinchWorldCenter.x * this.zoom;
      this.panY = midY + this.pinchWorldCenter.y * this.zoom;
      this.emitStatus();
      this.requestRedraw();
    }
  };

  private onTouchEnd = () => {
    this.activeTouchMode = 'none';
  };

  private onDoubleClick = (e: MouseEvent) => {
    if (e.button === 1) {
      this.zoomToFit();
      return;
    }
    if (this.tool === 'polyline' && this.draftPoints.length >= 2) {
      this.commitPolyline(false);
    } else if (this.tool === 'spline' && this.draftPoints.length >= 2) {
      this.commitSpline(false);
    } else if (this.tool === 'area' && this.measurePoints.length >= 3) {
      this.finalizeAreaMeasurement();
    }
  };

  private onWheel = (e: WheelEvent) => {
    e.preventDefault();
    const pos = this.getLocalScreenPos(e);
    const factor = e.deltaY < 0 ? 1.14 : 1 / 1.14;
    this.zoomByFactor(factor, pos.x, pos.y);
  };

  private onContextMenu = (e: MouseEvent) => {
    e.preventDefault();
    const pos = this.getLocalScreenPos(e);
    const world = this.resolveCursorWorld(pos.x, pos.y);
    const hitId = this.hitTestEntity(pos.x, pos.y);
    if (hitId !== null && this.tool === 'select' && !this.selectedIds.has(hitId)) {
      this.selectedIds = new Set([hitId]);
      this.emitSelection();
      this.requestRedraw();
    }
    const hitEnt = hitId !== null ? this.entities.find((ent) => ent.id === hitId) ?? null : null;
    const selectedEntities = this.entities.filter((ent) => this.selectedIds.has(ent.id));
    const canExplode = selectedEntities.some((ent) => ent.kind === 'rectangle' || ent.kind === 'polyline' || ent.kind === 'curve');
    const canJoin = selectedEntities.filter((ent) => ent.kind === 'line' || (ent.kind === 'polyline' && !ent.closed)).length >= 2;
    const isDrafting = this.draftPoints.length > 0 || this.offsetSourceId !== null || this.firstPickEntityId !== null || this.matchSourceEntity !== null;

    if (this.callbacks.onContextMenuRequested) {
      this.callbacks.onContextMenuRequested({
        clientX: e.clientX,
        clientY: e.clientY,
        worldX: world.x,
        worldY: world.y,
        hitEntityId: hitId,
        hitEntityKind: hitEnt?.kind ?? null,
        selectedCount: this.selectedIds.size,
        tool: this.tool,
        isDrafting,
        lastCommand: this.lastCommand,
        canExplode,
        canJoin,
        isLayerIsolated: this.preIsolateVisibility !== null,
      });
    } else if (this.tool === 'polyline' && this.draftPoints.length >= 2) {
      this.commitPolyline(false);
    } else if (isDrafting) {
      this.cancelActiveAction();
    }
  };

  private onKeyDown = (e: KeyboardEvent) => {
    const target = e.target as HTMLElement | null;
    if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT')) {
      return;
    }
    if (e.code === 'Space') {
      this.spaceHeld = true;
      this.canvas.style.cursor = 'grab';
      return;
    }
    if (e.key === 'Shift') this.shiftHeld = true;

    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z') {
      e.preventDefault();
      if (e.shiftKey) this.redo();
      else this.undo();
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'y') {
      e.preventDefault();
      this.redo();
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'd') {
      e.preventDefault();
      this.duplicateSelected();
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'a') {
      e.preventDefault();
      this.selectAll();
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'c' && this.selectedIds.size > 0) {
      e.preventDefault();
      this.copySelectedToClipboard(false);
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'x' && this.selectedIds.size > 0) {
      e.preventDefault();
      this.copySelectedToClipboard(true);
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'v') {
      e.preventDefault();
      this.pasteFromClipboard();
      return;
    }

    if (e.key === 'Escape') {
      this.draftPoints = [];
      this.offsetSourceId = null;
      this.firstPickEntityId = null;
      this.matchSourceEntity = null;
      this.measurePoints = [];
      this.measureSummary = null;
      this.activePolarRay = null;
      if (this.tool !== 'select') this.setTool('select');
      else {
        this.selectedIds.clear();
        this.emitSelection();
      }
      this.emitDynamicInput();
      this.requestRedraw();
      return;
    }
    if (e.key === 'Enter' && this.tool === 'polyline' && this.draftPoints.length >= 2) {
      this.commitPolyline(false);
      return;
    }
    if (e.key === 'Enter' && this.tool === 'spline' && this.draftPoints.length >= 2) {
      this.commitSpline(false);
      return;
    }
    if (e.key === 'Enter' && this.tool === 'area' && this.measurePoints.length >= 3) {
      this.finalizeAreaMeasurement();
      return;
    }
    if ((e.key === 'Delete' || e.key === 'Backspace') && this.selectedIds.size > 0) {
      e.preventDefault();
      this.deleteSelected();
      return;
    }
    if (e.key === 'F3') {
      e.preventDefault();
      this.setSnapEnabled(!this.snapEnabled);
      this.logCommand(`Object Snap ${this.snapEnabled ? 'ON' : 'OFF'} (F3).`, 'info');
      return;
    }
    if (e.key === 'F7') {
      e.preventDefault();
      this.setGridVisible(!this.showGrid);
      this.logCommand(`Grid ${this.showGrid ? 'ON' : 'OFF'} (F7).`, 'info');
      return;
    }
    if (e.key === 'F8') {
      e.preventDefault();
      this.setOrthoEnabled(!this.orthoEnabled);
      this.logCommand(`Ortho ${this.orthoEnabled ? 'ON' : 'OFF'} (F8).`, 'info');
      return;
    }
    if (e.key === 'F10') {
      e.preventDefault();
      this.setPolarEnabled(!this.polarEnabled);
      this.logCommand(`Polar Tracking ${this.polarEnabled ? `ON (${this.polarIncrementDeg}°)` : 'OFF'} (F10).`, 'info');
      return;
    }
    if (e.key === 'F12') {
      e.preventDefault();
      this.setDynamicInputEnabled(!this.dynamicInputEnabled);
      this.logCommand(`Dynamic Input ${this.dynamicInputEnabled ? 'ON' : 'OFF'} (F12).`, 'info');
      return;
    }

    const k = e.key.toLowerCase();
    if (!e.ctrlKey && !e.metaKey && !e.altKey) {
      if (k === 'f') this.zoomToFit();
      else if (k === 'v') this.setTool('select');
      else if (k === 'l') this.setTool('line');
      else if (k === 'p') this.setTool('polyline');
      else if (k === 'r') this.setTool('rectangle');
      else if (k === 'c') {
        if (this.tool === 'polyline' && this.draftPoints.length >= 3) this.commitPolyline(true);
        else if (this.tool === 'spline' && this.draftPoints.length >= 3) this.commitSpline(true);
        else this.setTool('circle');
      } else if (k === 'a') this.setTool('arc');
      else if (k === 'e') this.setTool('ellipse');
      else if (k === 'h') this.setTool('hatch');
      else if (k === 't') this.setTool('text');
      else if (k === 'd') this.setTool('dimension');
      else if (k === 'i') this.setTool('measure');
      else if (k === 'm') this.setTool('move');
      else if (k === 'o') this.setTool('offset');
    }
  };

  private onKeyUp = (e: KeyboardEvent) => {
    if (e.code === 'Space') {
      this.spaceHeld = false;
      if (!this.isPanning) {
        this.canvas.style.cursor = this.tool === 'select' ? 'default' : 'crosshair';
      }
    }
    if (e.key === 'Shift') this.shiftHeld = false;
  };

  private bindEvents() {
    this.canvas.addEventListener('mousedown', this.onMouseDown);
    this.canvas.addEventListener('mouseleave', this.onMouseLeave);
    window.addEventListener('mousemove', this.onMouseMove);
    window.addEventListener('mouseup', this.onMouseUp);
    this.canvas.addEventListener('touchstart', this.onTouchStart, { passive: false });
    this.canvas.addEventListener('touchmove', this.onTouchMove, { passive: false });
    this.canvas.addEventListener('touchend', this.onTouchEnd);
    this.canvas.addEventListener('dblclick', this.onDoubleClick);
    this.canvas.addEventListener('wheel', this.onWheel, { passive: false });
    this.canvas.addEventListener('contextmenu', this.onContextMenu);
    window.addEventListener('keydown', this.onKeyDown);
    window.addEventListener('keyup', this.onKeyUp);
  }

  private unbindEvents() {
    this.canvas.removeEventListener('mousedown', this.onMouseDown);
    this.canvas.removeEventListener('mouseleave', this.onMouseLeave);
    window.removeEventListener('mousemove', this.onMouseMove);
    window.removeEventListener('mouseup', this.onMouseUp);
    this.canvas.removeEventListener('touchstart', this.onTouchStart);
    this.canvas.removeEventListener('touchmove', this.onTouchMove);
    this.canvas.removeEventListener('touchend', this.onTouchEnd);
    this.canvas.removeEventListener('dblclick', this.onDoubleClick);
    this.canvas.removeEventListener('wheel', this.onWheel);
    this.canvas.removeEventListener('contextmenu', this.onContextMenu);
    window.removeEventListener('keydown', this.onKeyDown);
    window.removeEventListener('keyup', this.onKeyUp);
  }

  private getLocalScreenPos(e: MouseEvent): { x: number; y: number } {
    const rect = this.canvas.getBoundingClientRect();
    return { x: e.clientX - rect.left, y: e.clientY - rect.top };
  }

  // --- Modify Transform Actions ---

  private applyMoveSelected(dx: number, dy: number) {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    this.entities = this.entities.map((ent) =>
      this.selectedIds.has(ent.id) && !this.isEntityLocked(ent) ? translateEntityCopy(ent, dx, dy) : ent,
    );
    this.dirty = true;
    this.draftPoints = [];
    this.setTool('select');
    this.emitAll();
    this.requestRedraw();
  }

  private applyCopySelected(dx: number, dy: number) {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    for (const id of this.selectedIds) {
      const src = this.entities.find((e) => e.id === id);
      if (!src) continue;
      const copy = translateEntityCopy(src, dx, dy);
      copy.id = this.nextLocalId--;
      this.entities.push(copy);
    }
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  private applyRotateSelected(center: CadScenePointDto, radians: number) {
    if (this.readOnly || this.selectedIds.size === 0) return;
    this.pushUndo();
    this.entities = this.entities.map((ent) =>
      this.selectedIds.has(ent.id) && !this.isEntityLocked(ent) ? rotateEntityCopy(ent, center.x, center.y, radians) : ent,
    );
    this.dirty = true;
    this.draftPoints = [];
    this.setTool('select');
    this.emitAll();
    this.requestRedraw();
  }

  private applyMirrorSelected(p1: CadScenePointDto, p2: CadScenePointDto) {
    if (this.readOnly || this.selectedIds.size === 0) return;
    if (Math.hypot(p2.x - p1.x, p2.y - p1.y) < 1e-4) return;
    this.pushUndo();
    const added: number[] = [];
    for (const id of this.selectedIds) {
      const src = this.entities.find((e) => e.id === id);
      if (!src) continue;
      const copy = mirrorEntityCopy(src, p1.x, p1.y, p2.x, p2.y);
      copy.id = this.nextLocalId--;
      this.entities.push(copy);
      added.push(copy.id);
    }
    this.selectedIds = new Set(added);
    this.dirty = true;
    this.draftPoints = [];
    this.setTool('select');
    this.emitAll();
    this.requestRedraw();
  }

  private applyScaleSelected(center: CadScenePointDto, factor: number) {
    if (this.readOnly || this.selectedIds.size === 0 || factor <= 0) return;
    this.pushUndo();
    this.entities = this.entities.map((ent) =>
      this.selectedIds.has(ent.id) && !this.isEntityLocked(ent) ? scaleEntityCopy(ent, center.x, center.y, factor) : ent,
    );
    this.dirty = true;
    this.draftPoints = [];
    this.setTool('select');
    this.emitAll();
    this.requestRedraw();
  }

  private applyOffsetEntity(entityId: number, sidePoint: CadScenePointDto, explicitDistance?: number) {
    const src = this.entities.find((e) => e.id === entityId);
    if (!src) {
      this.offsetSourceId = null;
      return;
    }
    const offsetCopy = offsetEntityCopy(src, sidePoint, explicitDistance);
    if (!offsetCopy) {
      this.callbacks.onCommandMessage?.('Cannot offset this entity with the chosen distance.');
      return;
    }
    this.pushUndo();
    offsetCopy.id = this.nextLocalId--;
    this.entities.push(offsetCopy);
    this.selectedIds = new Set([offsetCopy.id]);
    this.offsetSourceId = null;
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
  }

  // --- Drafting commit logic ---

  private commitDraftPoint(pt: CadScenePointDto) {
    this.commitDraftPointCore(pt);
    this.emitDynamicInput();
  }

  private commitDraftPointCore(pt: CadScenePointDto) {
    if (this.readOnly) return;

    // Modify tools consume draftPoints first
    if (this.tool === 'move') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
        this.callbacks.onCommandMessage?.('MOVE: Specify destination point');
      } else {
        this.applyMoveSelected(pt.x - this.draftPoints[0].x, pt.y - this.draftPoints[0].y);
      }
      this.requestRedraw();
      return;
    }
    if (this.tool === 'copy') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
        this.callbacks.onCommandMessage?.('COPY: Click placement points (Esc / Right-click to stop)');
      } else {
        this.applyCopySelected(pt.x - this.draftPoints[0].x, pt.y - this.draftPoints[0].y);
      }
      this.requestRedraw();
      return;
    }
    if (this.tool === 'rotate') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
        this.callbacks.onCommandMessage?.('ROTATE: Type angle in degrees or click target direction');
      } else {
        const c = this.draftPoints[0];
        const rad = Math.atan2(pt.y - c.y, pt.x - c.x);
        this.applyRotateSelected(c, rad);
      }
      this.requestRedraw();
      return;
    }
    if (this.tool === 'mirror') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
        this.callbacks.onCommandMessage?.('MIRROR: Specify second point of mirror axis');
      } else {
        this.applyMirrorSelected(this.draftPoints[0], pt);
      }
      this.requestRedraw();
      return;
    }
    if (this.tool === 'scale') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
        this.callbacks.onCommandMessage?.('SCALE: Type scale factor (e.g. 1.5) or click reference then target');
      } else if (this.draftPoints.length === 1) {
        this.draftPoints.push(pt);
        this.callbacks.onCommandMessage?.('SCALE: Specify target distance point');
      } else {
        const c = this.draftPoints[0];
        const refD = Math.max(1e-4, Math.hypot(this.draftPoints[1].x - c.x, this.draftPoints[1].y - c.y));
        const tgtD = Math.max(1e-4, Math.hypot(pt.x - c.x, pt.y - c.y));
        this.applyScaleSelected(c, tgtD / refD);
      }
      this.requestRedraw();
      return;
    }

    const layer = this.getLayerById(this.activeLayerId);
    if (layer.isLocked) {
      this.callbacks.onCommandMessage?.(`Layer "${layer.name}" is locked.`);
      return;
    }

    if (this.tool === 'line') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
      } else {
        const start = this.draftPoints[0];
        if (Math.hypot(pt.x - start.x, pt.y - start.y) > 1e-4) {
          this.pushUndo();
          const entity: CadSceneEntityDto = {
            id: this.nextLocalId--,
            kind: 'line',
            layerId: this.activeLayerId,
            name: `Line-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: layer.lineWeight,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            x1: start.x,
            y1: start.y,
            x2: pt.x,
            y2: pt.y,
          };
          this.entities.push(entity);
          this.dirty = true;
          this.draftPoints = [pt];
          this.emitAll();
        }
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'polyline' || this.tool === 'spline') {
      this.draftPoints.push(pt);
      this.requestRedraw();
      return;
    }

    if (this.tool === 'rectangle') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
      } else {
        const a = this.draftPoints[0];
        const w = Math.abs(pt.x - a.x);
        const h = Math.abs(pt.y - a.y);
        if (w > 1e-4 && h > 1e-4) {
          this.pushUndo();
          this.entities.push({
            id: this.nextLocalId--,
            kind: 'rectangle',
            layerId: this.activeLayerId,
            name: `Rect-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: layer.lineWeight,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            x: Math.min(a.x, pt.x),
            y: Math.min(a.y, pt.y),
            width: w,
            height: h,
            cornerRadiusX: 0,
            cornerRadiusY: 0,
            rotation: 0,
          });
          this.dirty = true;
          this.draftPoints = [];
          this.emitAll();
        }
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'polygon') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
      } else {
        const poly = createRegularPolygonEntity(this.draftPoints[0], pt, this.polygonSides, layer, this.nextLocalId--);
        if (poly) {
          this.pushUndo();
          this.entities.push(poly);
          this.dirty = true;
          this.draftPoints = [];
          this.emitAll();
        }
      }
      this.emitDynamicInput();
      this.requestRedraw();
      return;
    }

    if (this.tool === 'circle') {
      if (this.draftPoints.length === 0) {
        this.draftPoints = [pt];
      } else {
        const c = this.draftPoints[0];
        const r = Math.hypot(pt.x - c.x, pt.y - c.y);
        if (r > 1e-4) {
          this.pushUndo();
          this.entities.push({
            id: this.nextLocalId--,
            kind: 'circle',
            layerId: this.activeLayerId,
            name: `Circle-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: layer.lineWeight,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            cx: c.x,
            cy: c.y,
            radius: r,
          });
          this.dirty = true;
          this.draftPoints = [];
          this.emitAll();
        }
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'ellipse') {
      if (this.draftPoints.length < 2) {
        this.draftPoints.push(pt);
      } else {
        const c = this.draftPoints[0];
        const pRx = this.draftPoints[1];
        const rx = Math.max(0.5, Math.hypot(pRx.x - c.x, pRx.y - c.y));
        const ry = Math.max(0.5, Math.hypot(pt.x - c.x, pt.y - c.y));
        this.pushUndo();
        this.entities.push({
          id: this.nextLocalId--,
          kind: 'ellipse',
          layerId: this.activeLayerId,
          name: `Ellipse-${Math.abs(this.nextLocalId)}`,
          colorHex: layer.colorHex,
          useLayerColor: true,
          lineWeight: layer.lineWeight,
          lineType: 'continuous',
          isVisible: true,
          isLocked: false,
          cx: c.x,
          cy: c.y,
          radiusX: rx,
          radiusY: ry,
          rotation: 0,
        });
        this.dirty = true;
        this.draftPoints = [];
        this.emitAll();
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'arc') {
      if (this.draftPoints.length < 2) {
        this.draftPoints.push(pt);
      } else {
        const arc = solveThreePointArc(this.draftPoints[0], this.draftPoints[1], pt);
        if (arc) {
          this.pushUndo();
          this.entities.push({
            id: this.nextLocalId--,
            kind: 'arc',
            layerId: this.activeLayerId,
            name: `Arc-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: layer.lineWeight,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            cx: arc.cx,
            cy: arc.cy,
            radius: arc.radius,
            startAngle: arc.startAngle,
            sweepAngle: arc.sweepAngle,
          });
          this.dirty = true;
          this.emitAll();
        }
        this.draftPoints = [];
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'dimangular') {
      if (this.draftPoints.length < 2) {
        this.draftPoints.push(pt);
        if (this.draftPoints.length === 1) this.logCommand('DIMANGULAR: Click point on first ray.', 'info');
        else this.logCommand('DIMANGULAR: Click point on second ray.', 'info');
      } else {
        const vertex = this.draftPoints[0];
        const r1 = this.draftPoints[1];
        const r2 = pt;
        const a1 = Math.atan2(r1.y - vertex.y, r1.x - vertex.x);
        const a2 = Math.atan2(r2.y - vertex.y, r2.x - vertex.x);
        let diff = Math.abs(a2 - a1);
        if (diff > Math.PI) diff = Math.PI * 2 - diff;
        const deg = (diff * 180) / Math.PI;
        if (deg > 0.1) {
          this.pushUndo();
          const dimEnt: CadSceneEntityDto = {
            id: this.nextLocalId--,
            kind: 'dimension',
            layerId: this.activeLayerId,
            name: `AngDim-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: 0.18,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            dimKind: 'angular',
            x1: r1.x,
            y1: r1.y,
            x2: r2.x,
            y2: r2.y,
            px: vertex.x,
            py: vertex.y,
            measurement: deg,
            displayText: `${deg.toFixed(1)}°`,
            textHeight: 5,
          };
          this.entities.push(dimEnt);
          this.dirty = true;
          this.callbacks.onLocalScenePatch?.('upsert', [structuredClone(dimEnt)], null, null);
          this.logCommand(`DIMANGULAR: Created ${deg.toFixed(1)}° dimension.`, 'info');
          this.emitAll();
        }
        this.draftPoints = [];
      }
      this.requestRedraw();
      return;
    }

    if (this.tool === 'dimension') {
      if (this.draftPoints.length < 2) {
        this.draftPoints.push(pt);
      } else {
        const p1 = this.draftPoints[0];
        const p2 = this.draftPoints[1];
        const dist = Math.hypot(p2.x - p1.x, p2.y - p1.y);
        if (dist > 1e-4) {
          this.pushUndo();
          this.entities.push({
            id: this.nextLocalId--,
            kind: 'dimension',
            layerId: this.activeLayerId,
            name: `Dim-${Math.abs(this.nextLocalId)}`,
            colorHex: layer.colorHex,
            useLayerColor: true,
            lineWeight: 0.18,
            lineType: 'continuous',
            isVisible: true,
            isLocked: false,
            dimKind: 'aligned',
            x1: p1.x,
            y1: p1.y,
            x2: p2.x,
            y2: p2.y,
            px: pt.x,
            py: pt.y,
            measurement: dist,
            displayText: dist.toFixed(2),
            textHeight: Math.max(2.5, Math.min(18, dist * 0.08)),
          });
          this.dirty = true;
          this.emitAll();
        }
        this.draftPoints = [];
      }
      this.requestRedraw();
    }
  }

  private commitPolyline(closed: boolean) {
    if (this.draftPoints.length < 2) {
      this.draftPoints = [];
      return;
    }
    const layer = this.getLayerById(this.activeLayerId);
    this.pushUndo();
    const created: CadSceneEntityDto = {
      id: this.nextLocalId--,
      kind: 'polyline',
      layerId: this.activeLayerId,
      name: `Polyline-${Math.abs(this.nextLocalId)}`,
      colorHex: layer.colorHex,
      useLayerColor: true,
      lineWeight: layer.lineWeight,
      lineType: 'continuous',
      isVisible: true,
      isLocked: false,
      points: structuredClone(this.draftPoints),
      closed,
    };
    this.entities.push(created);
    this.dirty = true;
    this.draftPoints = [];
    this.callbacks.onLocalScenePatch?.('upsert', [structuredClone(created)], null, null);
    this.emitAll();
    this.requestRedraw();
  }

  private commitSpline(closed: boolean) {
    if (this.draftPoints.length < 2) {
      this.draftPoints = [];
      return;
    }
    const layer = this.getLayerById(this.activeLayerId);
    this.pushUndo();
    const created: CadSceneEntityDto = {
      id: this.nextLocalId--,
      kind: 'spline',
      layerId: this.activeLayerId,
      name: `Spline-${Math.abs(this.nextLocalId)}`,
      colorHex: layer.colorHex,
      useLayerColor: true,
      lineWeight: layer.lineWeight,
      lineType: 'continuous',
      isVisible: true,
      isLocked: false,
      points: structuredClone(this.draftPoints),
      closed,
    };
    this.entities.push(created);
    this.dirty = true;
    this.draftPoints = [];
    this.callbacks.onLocalScenePatch?.('upsert', [structuredClone(created)], null, null);
    this.logCommand(`SPLINE: Created ${closed ? 'closed ' : ''}smooth spline (${created.points?.length ?? 0} fit points).`, 'info');
    this.emitAll();
    this.requestRedraw();
  }

  private updateAreaSummary() {
    const pts = this.measurePoints;
    if (pts.length < 2) {
      this.measureSummary = `AREA: ${pts.length} pt (click ≥3 vertices, Enter to finish)`;
      return;
    }
    let perim = 0;
    for (let i = 0; i < pts.length - 1; i++) {
      perim += Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
    }
    if (pts.length >= 3) {
      perim += Math.hypot(pts[0].x - pts[pts.length - 1].x, pts[0].y - pts[pts.length - 1].y);
      let area2 = 0;
      for (let i = 0; i < pts.length; i++) {
        const a = pts[i];
        const b = pts[(i + 1) % pts.length];
        area2 += a.x * b.y - b.x * a.y;
      }
      const area = Math.abs(area2) * 0.5;
      this.measureSummary = `Area = ${area.toFixed(2)} mm²  Perim = ${perim.toFixed(2)} mm (${pts.length} pts)`;
    } else {
      this.measureSummary = `Perim = ${perim.toFixed(2)} mm (click ≥3 pts)`;
    }
  }

  private finalizeAreaMeasurement() {
    this.updateAreaSummary();
    if (this.measureSummary) this.logCommand(`AREA: ${this.measureSummary}`, 'info');
    this.emitStatus();
    this.requestRedraw();
  }

  // --- OSnap & Ortho ---

  private resolveCursorWorld(sx: number, sy: number): SnapResult {
    let raw = this.screenToWorld(sx, sy);
    this.activePolarRay = null;

    const anchor = this.draftPoints[this.draftPoints.length - 1] ?? this.measurePoints[this.measurePoints.length - 1];
    if (anchor && (this.orthoEnabled || this.shiftHeld) && this.tool !== 'select') {
      const dx = raw.x - anchor.x;
      const dy = raw.y - anchor.y;
      if (Math.abs(dx) >= Math.abs(dy)) raw = { x: raw.x, y: anchor.y };
      else raw = { x: anchor.x, y: raw.y };
    } else if (anchor && this.polarEnabled && this.tool !== 'select') {
      const dx = raw.x - anchor.x;
      const dy = raw.y - anchor.y;
      const dist = Math.hypot(dx, dy);
      if (dist > 3 / this.zoom) {
        const deg = ((Math.atan2(dy, dx) * 180) / Math.PI + 360) % 360;
        const inc = Math.max(5, this.polarIncrementDeg);
        const nearest = Math.round(deg / inc) * inc;
        const delta = Math.abs(deg - nearest);
        const wrappedDelta = Math.min(delta, 360 - delta);
        if (wrappedDelta <= 4.5) {
          const snappedDeg = nearest % 360;
          const rad = (snappedDeg * Math.PI) / 180;
          raw = { x: anchor.x + Math.cos(rad) * dist, y: anchor.y + Math.sin(rad) * dist };
          this.activePolarRay = { anchor, angleDeg: snappedDeg };
        }
      }
    }

    if (!this.snapEnabled) {
      return { x: raw.x, y: raw.y, kind: 'none' };
    }

    const snapRadiusWorld = 11 / this.zoom;
    let best: SnapResult | null = null;
    let bestDist = snapRadiusWorld;

    const consider = (x: number, y: number, kind: SnapKind) => {
      const d = Math.hypot(x - raw.x, y - raw.y);
      if (d < bestDist) {
        bestDist = d;
        best = { x, y, kind };
      }
    };

    const visibleEntities: CadSceneEntityDto[] = [];
    for (const ent of this.entities) {
      if (this.activeGripDrag && ent.id === this.activeGripDrag.entityId) continue;
      const layer = this.getLayerById(ent.layerId);
      if (!this.isLayerRenderable(layer) || ent.isVisible === false) continue;
      visibleEntities.push(ent);

      if (ent.kind === 'line' && ent.x1 !== undefined && ent.y1 !== undefined && ent.x2 !== undefined && ent.y2 !== undefined) {
        if (this.osnap.endpoint) {
          consider(ent.x1, ent.y1, 'endpoint');
          consider(ent.x2, ent.y2, 'endpoint');
        }
        if (this.osnap.midpoint) {
          consider((ent.x1 + ent.x2) * 0.5, (ent.y1 + ent.y2) * 0.5, 'midpoint');
        }
      } else if (ent.kind === 'circle' && ent.cx !== undefined && ent.cy !== undefined && ent.radius !== undefined) {
        if (this.osnap.center) consider(ent.cx, ent.cy, 'center');
        if (this.osnap.quadrant) {
          consider(ent.cx + ent.radius, ent.cy, 'quadrant');
          consider(ent.cx - ent.radius, ent.cy, 'quadrant');
          consider(ent.cx, ent.cy + ent.radius, 'quadrant');
          consider(ent.cx, ent.cy - ent.radius, 'quadrant');
        }
      } else if (ent.kind === 'arc' && ent.cx !== undefined && ent.cy !== undefined && ent.radius !== undefined && ent.startAngle !== undefined && ent.sweepAngle !== undefined) {
        if (this.osnap.center) consider(ent.cx, ent.cy, 'center');
        if (this.osnap.endpoint) {
          consider(ent.cx + Math.cos(ent.startAngle) * ent.radius, ent.cy + Math.sin(ent.startAngle) * ent.radius, 'endpoint');
          const end = ent.startAngle + ent.sweepAngle;
          consider(ent.cx + Math.cos(end) * ent.radius, ent.cy + Math.sin(end) * ent.radius, 'endpoint');
        }
      } else if (ent.kind === 'rectangle' && ent.x !== undefined && ent.y !== undefined && ent.width !== undefined && ent.height !== undefined) {
        const x1 = ent.x;
        const y1 = ent.y;
        const x2 = x1 + ent.width;
        const y2 = y1 + ent.height;
        if (this.osnap.endpoint) {
          consider(x1, y1, 'endpoint');
          consider(x2, y1, 'endpoint');
          consider(x2, y2, 'endpoint');
          consider(x1, y2, 'endpoint');
        }
        if (this.osnap.midpoint) {
          consider((x1 + x2) * 0.5, y1, 'midpoint');
          consider((x1 + x2) * 0.5, y2, 'midpoint');
          consider(x1, (y1 + y2) * 0.5, 'midpoint');
          consider(x2, (y1 + y2) * 0.5, 'midpoint');
        }
        if (this.osnap.center) consider((x1 + x2) * 0.5, (y1 + y2) * 0.5, 'center');
      } else if ((ent.kind === 'polyline' || ent.kind === 'curve' || ent.kind === 'spline') && ent.points) {
        for (let i = 0; i < ent.points.length; i++) {
          const p = ent.points[i];
          if (this.osnap.endpoint) consider(p.x, p.y, 'endpoint');
          if (this.osnap.midpoint && i + 1 < ent.points.length) {
            const q = ent.points[i + 1];
            consider((p.x + q.x) * 0.5, (p.y + q.y) * 0.5, 'midpoint');
          }
        }
      }

      if (this.osnap.perpendicular && anchor) {
        const perp = findPerpendicularPoint(anchor, ent);
        if (perp) consider(perp.x, perp.y, 'perpendicular');
      }
    }

    if (this.osnap.intersection) {
      for (const hit of findNearbyIntersections(visibleEntities, raw.x, raw.y, snapRadiusWorld)) {
        consider(hit.x, hit.y, 'intersection');
      }
    }

    if (best) return best;

    if (this.osnap.grid) {
      const step = this.computeGridStep();
      const gx = Math.round(raw.x / step) * step;
      const gy = Math.round(raw.y / step) * step;
      if (Math.hypot(gx - raw.x, gy - raw.y) <= 7 / this.zoom) {
        return { x: gx, y: gy, kind: 'grid' };
      }
    }

    return { x: raw.x, y: raw.y, kind: 'none' };
  }

  // --- Hit Testing ---

  private hitTestCommentPin(sx: number, sy: number): string | null {
    for (let i = this.comments.length - 1; i >= 0; i--) {
      const c = this.comments[i];
      if (c.worldX === null || c.worldX === undefined || c.worldY === null || c.worldY === undefined) continue;
      const s = this.worldToScreen(c.worldX, c.worldY);
      if (Math.hypot(sx - s.x, sy - s.y) <= 13) return c.id;
    }
    return null;
  }

  private hitTestGripHandle(sx: number, sy: number): { entityId: number; gripIndex: number; original: CadSceneEntityDto } | null {
    for (const id of this.selectedIds) {
      const ent = this.entities.find((e) => e.id === id);
      if (!ent || this.isEntityLocked(ent)) continue;
      const grips = getEntityGrips(ent);
      for (const g of grips) {
        const s = this.worldToScreen(g.x, g.y);
        if (Math.abs(sx - s.x) <= 7 && Math.abs(sy - s.y) <= 7) {
          return { entityId: ent.id, gripIndex: g.index, original: structuredClone(ent) };
        }
      }
    }
    return null;
  }

  private hitTestEntity(sx: number, sy: number): number | null {
    const world = this.screenToWorld(sx, sy);
    const tol = 8 / this.zoom;
    let bestId: number | null = null;
    let bestDist = tol;

    for (let i = this.entities.length - 1; i >= 0; i--) {
      const ent = this.entities[i];
      const layer = this.getLayerById(ent.layerId);
      if (!this.isLayerRenderable(layer) || ent.isVisible === false) continue;
      const d = this.distanceToEntity(ent, world.x, world.y);
      if (d <= bestDist) {
        bestDist = d;
        bestId = ent.id;
      }
    }
    return bestId;
  }

  private distanceToEntity(e: CadSceneEntityDto, px: number, py: number): number {
    switch (e.kind) {
      case 'line':
        if (e.x1 === undefined || e.y1 === undefined || e.x2 === undefined || e.y2 === undefined) return Infinity;
        return distPointToSegment(px, py, e.x1, e.y1, e.x2, e.y2);
      case 'circle':
        if (e.cx === undefined || e.cy === undefined || e.radius === undefined) return Infinity;
        return Math.abs(Math.hypot(px - e.cx, py - e.cy) - e.radius);
      case 'arc': {
        if (e.cx === undefined || e.cy === undefined || e.radius === undefined || e.startAngle === undefined || e.sweepAngle === undefined) return Infinity;
        const radial = Math.abs(Math.hypot(px - e.cx, py - e.cy) - e.radius);
        const angle = Math.atan2(py - e.cy, px - e.cx);
        if (isAngleInSweep(angle, e.startAngle, e.sweepAngle)) return radial;
        const sx = e.cx + Math.cos(e.startAngle) * e.radius;
        const sy = e.cy + Math.sin(e.startAngle) * e.radius;
        const ex = e.cx + Math.cos(e.startAngle + e.sweepAngle) * e.radius;
        const ey = e.cy + Math.sin(e.startAngle + e.sweepAngle) * e.radius;
        return Math.min(Math.hypot(px - sx, py - sy), Math.hypot(px - ex, py - ey));
      }
      case 'rectangle': {
        if (e.x === undefined || e.y === undefined || e.width === undefined || e.height === undefined) return Infinity;
        const x1 = e.x;
        const y1 = e.y;
        const x2 = x1 + e.width;
        const y2 = y1 + e.height;
        return Math.min(
          distPointToSegment(px, py, x1, y1, x2, y1),
          distPointToSegment(px, py, x2, y1, x2, y2),
          distPointToSegment(px, py, x2, y2, x1, y2),
          distPointToSegment(px, py, x1, y2, x1, y1),
        );
      }
      case 'ellipse': {
        if (e.cx === undefined || e.cy === undefined || e.radiusX === undefined || e.radiusY === undefined) return Infinity;
        const nx = (px - e.cx) / e.radiusX;
        const ny = (py - e.cy) / e.radiusY;
        const norm = Math.hypot(nx, ny);
        return Math.abs(norm - 1) * Math.min(e.radiusX, e.radiusY);
      }
      case 'polyline':
      case 'curve':
      case 'spline': {
        const pts = e.points;
        if (!pts || pts.length < 2) return Infinity;
        let min = Infinity;
        for (let i = 0; i < pts.length - 1; i++) {
          min = Math.min(min, distPointToSegment(px, py, pts[i].x, pts[i].y, pts[i + 1].x, pts[i + 1].y));
        }
        if (e.closed && pts.length > 2) {
          min = Math.min(min, distPointToSegment(px, py, pts[pts.length - 1].x, pts[pts.length - 1].y, pts[0].x, pts[0].y));
        }
        return min;
      }
      case 'text': {
        if (e.x === undefined || e.y === undefined) return Infinity;
        const h = e.textHeight || 10;
        const w = Math.max(h, (e.text?.length || 1) * h * 0.62);
        const cx = Math.min(Math.max(px, e.x), e.x + w);
        const cy = Math.min(Math.max(py, e.y), e.y + h);
        return Math.hypot(px - cx, py - cy);
      }
      case 'dimension': {
        if (e.x1 === undefined || e.y1 === undefined || e.x2 === undefined || e.y2 === undefined) return Infinity;
        const p = e.px !== undefined && e.py !== undefined ? { x: e.px, y: e.py } : { x: (e.x1 + e.x2) * 0.5, y: (e.y1 + e.y2) * 0.5 };
        return Math.min(
          distPointToSegment(px, py, e.x1, e.y1, e.x2, e.y2),
          Math.hypot(px - p.x, py - p.y),
        );
      }
      default:
        return Infinity;
    }
  }

  // --- Rendering ---

  private requestRedraw() {
    this.needsRedraw = true;
  }

  private scheduleRender() {
    const tick = () => {
      if (this.needsRedraw) {
        this.needsRedraw = false;
        this.renderFrame();
      }
      this.rafId = requestAnimationFrame(tick);
    };
    this.rafId = requestAnimationFrame(tick);
  }

  private renderFrame() {
    const ctx = this.ctx;
    ctx.save();
    ctx.setTransform(this.dpr, 0, 0, this.dpr, 0, 0);

    ctx.fillStyle = this.darkTheme ? '#0d1117' : '#f8fafc';
    ctx.fillRect(0, 0, this.cssWidth, this.cssHeight);

    if (this.showGrid) this.drawGrid(ctx);
    this.drawOriginAxes(ctx);

    const viewMinX = (0 - this.panX) / this.zoom;
    const viewMaxX = (this.cssWidth - this.panX) / this.zoom;
    const viewMinY = (this.panY - this.cssHeight) / this.zoom;
    const viewMaxY = (this.panY - 0) / this.zoom;

    for (const entity of this.entities) {
      const layer = this.getLayerById(entity.layerId);
      if (!this.isLayerRenderable(layer) || entity.isVisible === false) continue;

      const b = this.computeEntityBounds(entity);
      if (b && (b.maxX < viewMinX || b.minX > viewMaxX || b.maxY < viewMinY || b.minY > viewMaxY)) {
        continue;
      }

      const isSelected = this.selectedIds.has(entity.id);
      const isHovered = this.hoveredId === entity.id && !isSelected;
      const stroke = isSelected
        ? '#38bdf8'
        : isHovered
          ? '#7dd3fc'
          : this.resolveEntityColor(entity, layer);
      const lineWidth = Math.max(1.2, Math.min(4, (entity.lineWeight || 0.25) * 4.5)) + (isSelected ? 1.1 : 0);

      this.drawEntity(ctx, entity, stroke, lineWidth);
      if (isSelected) this.drawGripHandles(ctx, entity);
    }

    this.drawDraftPreview(ctx);
    this.drawMeasureOverlay(ctx);

    if (this.marqueeStartScreen && this.marqueeCurrentScreen) {
      const x0 = this.marqueeStartScreen.x;
      const y0 = this.marqueeStartScreen.y;
      const x1 = this.marqueeCurrentScreen.x;
      const y1 = this.marqueeCurrentScreen.y;
      const crossing = x1 < x0;
      ctx.save();
      ctx.fillStyle = crossing ? 'rgba(52, 211, 153, 0.14)' : 'rgba(56, 189, 248, 0.14)';
      ctx.strokeStyle = crossing ? '#34d399' : '#38bdf8';
      ctx.lineWidth = 1.2;
      if (crossing) ctx.setLineDash([5, 4]);
      ctx.fillRect(Math.min(x0, x1), Math.min(y0, y1), Math.abs(x1 - x0), Math.abs(y1 - y0));
      ctx.strokeRect(Math.min(x0, x1), Math.min(y0, y1), Math.abs(x1 - x0), Math.abs(y1 - y0));
      ctx.restore();
    }

    this.drawCommentPins(ctx);
    this.drawSnapMarker(ctx);
    this.drawCollaborators(ctx);

    ctx.restore();
  }

  private computeGridStep(): number {
    const minPx = 28;
    const rawWorld = minPx / this.zoom;
    const pow10 = Math.pow(10, Math.floor(Math.log10(rawWorld)));
    const norm = rawWorld / pow10;
    if (norm <= 1) return pow10;
    if (norm <= 2) return 2 * pow10;
    if (norm <= 5) return 5 * pow10;
    return 10 * pow10;
  }

  private drawGrid(ctx: CanvasRenderingContext2D) {
    const step = this.computeGridStep();
    const major = step * 5;
    const minX = Math.floor((0 - this.panX) / this.zoom / step) * step;
    const maxX = Math.ceil((this.cssWidth - this.panX) / this.zoom / step) * step;
    const minY = Math.floor((this.panY - this.cssHeight) / this.zoom / step) * step;
    const maxY = Math.ceil(this.panY / this.zoom / step) * step;

    const minorColor = this.darkTheme ? 'rgba(148, 163, 184, 0.08)' : 'rgba(15, 23, 42, 0.07)';
    const majorColor = this.darkTheme ? 'rgba(148, 163, 184, 0.18)' : 'rgba(15, 23, 42, 0.16)';

    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.strokeStyle = minorColor;
    for (let x = minX; x <= maxX; x += step) {
      if (Math.abs(x % major) < step * 0.01) continue;
      const sx = Math.round(x * this.zoom + this.panX) + 0.5;
      ctx.moveTo(sx, 0);
      ctx.lineTo(sx, this.cssHeight);
    }
    for (let y = minY; y <= maxY; y += step) {
      if (Math.abs(y % major) < step * 0.01) continue;
      const sy = Math.round(-y * this.zoom + this.panY) + 0.5;
      ctx.moveTo(0, sy);
      ctx.lineTo(this.cssWidth, sy);
    }
    ctx.stroke();

    ctx.beginPath();
    ctx.strokeStyle = majorColor;
    for (let x = Math.floor(minX / major) * major; x <= maxX; x += major) {
      const sx = Math.round(x * this.zoom + this.panX) + 0.5;
      ctx.moveTo(sx, 0);
      ctx.lineTo(sx, this.cssHeight);
    }
    for (let y = Math.floor(minY / major) * major; y <= maxY; y += major) {
      const sy = Math.round(-y * this.zoom + this.panY) + 0.5;
      ctx.moveTo(0, sy);
      ctx.lineTo(this.cssWidth, sy);
    }
    ctx.stroke();
  }

  private drawOriginAxes(ctx: CanvasRenderingContext2D) {
    const o = this.worldToScreen(0, 0);
    ctx.save();
    ctx.lineWidth = 1.2;
    if (o.y >= 0 && o.y <= this.cssHeight) {
      ctx.strokeStyle = 'rgba(248, 113, 113, 0.42)';
      ctx.beginPath();
      ctx.moveTo(0, Math.round(o.y) + 0.5);
      ctx.lineTo(this.cssWidth, Math.round(o.y) + 0.5);
      ctx.stroke();
    }
    if (o.x >= 0 && o.x <= this.cssWidth) {
      ctx.strokeStyle = 'rgba(74, 222, 128, 0.42)';
      ctx.beginPath();
      ctx.moveTo(Math.round(o.x) + 0.5, 0);
      ctx.lineTo(Math.round(o.x) + 0.5, this.cssHeight);
      ctx.stroke();
    }
    ctx.restore();
  }

  private applyLineTypeDash(ctx: CanvasRenderingContext2D, lineType?: string) {
    switch (lineType) {
      case 'dashed':
        ctx.setLineDash([9, 5]);
        break;
      case 'center':
        ctx.setLineDash([16, 4, 3, 4]);
        break;
      case 'dotted':
        ctx.setLineDash([2, 4]);
        break;
      default:
        ctx.setLineDash([]);
        break;
    }
  }

  private drawEntity(ctx: CanvasRenderingContext2D, e: CadSceneEntityDto, stroke: string, lineWidth: number, ghost = false) {
    ctx.save();
    ctx.strokeStyle = stroke;
    ctx.fillStyle = stroke;
    ctx.lineWidth = lineWidth;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    if (ghost) {
      ctx.globalAlpha = 0.72;
      ctx.setLineDash([6, 4]);
    } else {
      this.applyLineTypeDash(ctx, e.lineType);
    }

    switch (e.kind) {
      case 'line': {
        if (e.x1 === undefined || e.y1 === undefined || e.x2 === undefined || e.y2 === undefined) break;
        const a = this.worldToScreen(e.x1, e.y1);
        const b = this.worldToScreen(e.x2, e.y2);
        ctx.beginPath();
        ctx.moveTo(a.x, a.y);
        ctx.lineTo(b.x, b.y);
        ctx.stroke();
        break;
      }
      case 'circle': {
        if (e.cx === undefined || e.cy === undefined || e.radius === undefined) break;
        const c = this.worldToScreen(e.cx, e.cy);
        const rPx = Math.max(0.5, e.radius * this.zoom);
        ctx.beginPath();
        ctx.arc(c.x, c.y, rPx, 0, Math.PI * 2);
        if (!ghost) this.applyEntityFill(ctx, e, stroke, { minX: c.x - rPx, minY: c.y - rPx, maxX: c.x + rPx, maxY: c.y + rPx });
        ctx.stroke();
        break;
      }
      case 'arc': {
        if (e.cx === undefined || e.cy === undefined || e.radius === undefined || e.startAngle === undefined || e.sweepAngle === undefined) break;
        const c = this.worldToScreen(e.cx, e.cy);
        const sAngle = -e.startAngle;
        const eAngle = -(e.startAngle + e.sweepAngle);
        const anticlockwise = e.sweepAngle > 0;
        ctx.beginPath();
        ctx.arc(c.x, c.y, Math.max(0.5, e.radius * this.zoom), sAngle, eAngle, anticlockwise);
        ctx.stroke();
        break;
      }
      case 'rectangle': {
        if (e.x === undefined || e.y === undefined || e.width === undefined || e.height === undefined) break;
        const tl = this.worldToScreen(e.x, e.y + e.height);
        const sw = e.width * this.zoom;
        const sh = e.height * this.zoom;
        if (e.rotation && Math.abs(e.rotation) > 1e-6) {
          const center = this.worldToScreen(e.x + e.width * 0.5, e.y + e.height * 0.5);
          ctx.translate(center.x, center.y);
          ctx.rotate(-e.rotation);
          ctx.beginPath();
          ctx.rect(-sw * 0.5, -sh * 0.5, sw, sh);
          if (!ghost) this.applyEntityFill(ctx, e, stroke, { minX: -sw * 0.5, minY: -sh * 0.5, maxX: sw * 0.5, maxY: sh * 0.5 });
          ctx.stroke();
        } else {
          ctx.beginPath();
          ctx.rect(tl.x, tl.y, sw, sh);
          if (!ghost) this.applyEntityFill(ctx, e, stroke, { minX: tl.x, minY: tl.y, maxX: tl.x + sw, maxY: tl.y + sh });
          ctx.stroke();
        }
        break;
      }
      case 'ellipse': {
        if (e.cx === undefined || e.cy === undefined || e.radiusX === undefined || e.radiusY === undefined) break;
        const c = this.worldToScreen(e.cx, e.cy);
        const rxPx = Math.max(0.5, e.radiusX * this.zoom);
        const ryPx = Math.max(0.5, e.radiusY * this.zoom);
        ctx.beginPath();
        ctx.ellipse(c.x, c.y, rxPx, ryPx, -(e.rotation || 0), 0, Math.PI * 2);
        const maxR = Math.max(rxPx, ryPx);
        if (!ghost) this.applyEntityFill(ctx, e, stroke, { minX: c.x - maxR, minY: c.y - maxR, maxX: c.x + maxR, maxY: c.y + maxR });
        ctx.stroke();
        break;
      }
      case 'polyline':
      case 'curve': {
        const pts = e.points;
        if (!pts || pts.length < 2) break;
        ctx.beginPath();
        const screenPts = pts.map((p) => this.worldToScreen(p.x, p.y));
        ctx.moveTo(screenPts[0].x, screenPts[0].y);
        for (let i = 1; i < screenPts.length; i++) {
          ctx.lineTo(screenPts[i].x, screenPts[i].y);
        }
        if (e.closed) {
          ctx.closePath();
          if (!ghost) this.applyEntityFill(ctx, e, stroke, computeScreenBounds(screenPts));
        }
        ctx.stroke();
        break;
      }
      case 'spline': {
        const pts = e.points;
        if (!pts || pts.length < 2) break;
        const screenPts = pts.map((p) => this.worldToScreen(p.x, p.y));
        this.buildSmoothSplinePath(ctx, screenPts, Boolean(e.closed));
        if (e.closed && !ghost) {
          this.applyEntityFill(ctx, e, stroke, computeScreenBounds(screenPts));
        }
        ctx.stroke();
        break;
      }
      case 'text': {
        if (!e.text || e.x === undefined || e.y === undefined) break;
        const p = this.worldToScreen(e.x, e.y);
        const pxHeight = Math.max(8, (e.textHeight || 10) * this.zoom);
        if (pxHeight < 3) break;
        ctx.translate(p.x, p.y);
        if (e.rotation) ctx.rotate(-e.rotation);
        ctx.font = `500 ${pxHeight}px ui-monospace, "JetBrains Mono", "Segoe UI", sans-serif`;
        ctx.textBaseline = 'alphabetic';
        ctx.fillText(e.text, 0, 0);
        break;
      }
      case 'dimension': {
        if (e.segments && e.segments.length > 0) {
          ctx.beginPath();
          for (const seg of e.segments) {
            const a = this.worldToScreen(seg.x1, seg.y1);
            const b = this.worldToScreen(seg.x2, seg.y2);
            ctx.moveTo(a.x, a.y);
            ctx.lineTo(b.x, b.y);
          }
          ctx.stroke();
          break;
        }
        if (e.x1 === undefined || e.y1 === undefined || e.x2 === undefined || e.y2 === undefined) break;
        if (e.dimKind === 'radius' || e.dimKind === 'diameter') {
          this.drawRadialDimension(
            ctx,
            { x: e.x1, y: e.y1 },
            { x: e.x2, y: e.y2 },
            { x: e.px ?? e.x2, y: e.py ?? e.y2 },
            e.displayText || (e.dimKind === 'diameter' ? `Ø ${(e.measurement ?? 0).toFixed(2)}` : `R ${(e.measurement ?? 0).toFixed(2)}`),
            stroke,
          );
          break;
        }
        if (e.dimKind === 'angular' && e.px !== undefined && e.py !== undefined) {
          this.drawAngularDimension(
            ctx,
            { x: e.px, y: e.py },
            { x: e.x1, y: e.y1 },
            { x: e.x2, y: e.y2 },
            e.displayText || `${(e.measurement ?? 0).toFixed(1)}°`,
            stroke,
          );
          break;
        }
        this.drawSimpleDimension(
          ctx,
          { x: e.x1, y: e.y1 },
          { x: e.x2, y: e.y2 },
          { x: e.px ?? (e.x1 + e.x2) * 0.5, y: e.py ?? (e.y1 + e.y2) * 0.5 + 15 },
          e.displayText || Math.hypot(e.x2 - e.x1, e.y2 - e.y1).toFixed(2),
          stroke,
        );
        break;
      }
    }
    ctx.restore();
  }

  private applyEntityFill(
    ctx: CanvasRenderingContext2D,
    e: CadSceneEntityDto,
    fallbackColor: string,
    bounds: { minX: number; minY: number; maxX: number; maxY: number },
  ) {
    const pattern = e.fillPattern;
    if (!pattern || pattern === 'none') return;
    const fillColor = e.fillColorHex || fallbackColor;
    const opacity = e.fillOpacity ?? (pattern === 'solid' ? 0.24 : 0.48);

    ctx.save();
    ctx.clip();
    ctx.setLineDash([]);

    if (pattern === 'solid') {
      ctx.globalAlpha = opacity;
      ctx.fillStyle = fillColor;
      ctx.fillRect(bounds.minX - 2, bounds.minY - 2, bounds.maxX - bounds.minX + 4, bounds.maxY - bounds.minY + 4);
      ctx.restore();
      return;
    }

    ctx.globalAlpha = Math.min(0.12, opacity * 0.25);
    ctx.fillStyle = fillColor;
    ctx.fillRect(bounds.minX - 2, bounds.minY - 2, bounds.maxX - bounds.minX + 4, bounds.maxY - bounds.minY + 4);

    ctx.globalAlpha = opacity;
    ctx.strokeStyle = fillColor;
    ctx.lineWidth = 1;
    const step = 9;
    const w = bounds.maxX - bounds.minX;
    const h = bounds.maxY - bounds.minY;
    const span = Math.max(w, h) + step * 2;
    ctx.beginPath();
    if (pattern === 'horizontal') {
      for (let y = bounds.minY; y <= bounds.maxY; y += step) {
        ctx.moveTo(bounds.minX, y);
        ctx.lineTo(bounds.maxX, y);
      }
    } else if (pattern === 'vertical') {
      for (let x = bounds.minX; x <= bounds.maxX; x += step) {
        ctx.moveTo(x, bounds.minY);
        ctx.lineTo(x, bounds.maxY);
      }
    } else if (pattern === 'diagonal' || pattern === 'cross') {
      for (let d = -span; d <= span * 2; d += step) {
        ctx.moveTo(bounds.minX + d, bounds.minY);
        ctx.lineTo(bounds.minX + d - h, bounds.maxY);
      }
      if (pattern === 'cross') {
        for (let d = -span; d <= span * 2; d += step) {
          ctx.moveTo(bounds.minX + d, bounds.minY);
          ctx.lineTo(bounds.minX + d + h, bounds.maxY);
        }
      }
    }
    ctx.stroke();
    ctx.restore();
  }

  private buildSmoothSplinePath(ctx: CanvasRenderingContext2D, pts: { x: number; y: number }[], closed: boolean) {
    ctx.beginPath();
    if (pts.length === 0) return;
    ctx.moveTo(pts[0].x, pts[0].y);
    if (pts.length === 2) {
      ctx.lineTo(pts[1].x, pts[1].y);
      return;
    }
    const n = pts.length;
    const count = closed ? n : n - 1;
    for (let i = 0; i < count; i++) {
      const p0 = pts[(i - 1 + n) % n];
      const p1 = pts[i];
      const p2 = pts[(i + 1) % n];
      const p3 = pts[(i + 2) % n];
      const a = !closed && i === 0 ? p1 : p0;
      const d = !closed && i === n - 2 ? p2 : p3;
      const cp1x = p1.x + (p2.x - a.x) / 6;
      const cp1y = p1.y + (p2.y - a.y) / 6;
      const cp2x = p2.x - (d.x - p1.x) / 6;
      const cp2y = p2.y - (d.y - p1.y) / 6;
      ctx.bezierCurveTo(cp1x, cp1y, cp2x, cp2y, p2.x, p2.y);
    }
    if (closed) ctx.closePath();
  }

  private drawRadialDimension(
    ctx: CanvasRenderingContext2D,
    p1: CadScenePointDto,
    p2: CadScenePointDto,
    callout: CadScenePointDto,
    label: string,
    color: string,
  ) {
    const s1 = this.worldToScreen(p1.x, p1.y);
    const s2 = this.worldToScreen(p2.x, p2.y);
    const sc = this.worldToScreen(callout.x, callout.y);
    ctx.save();
    ctx.setLineDash([]);
    ctx.strokeStyle = color;
    ctx.lineWidth = 1.2;
    ctx.beginPath();
    ctx.moveTo(s1.x, s1.y);
    ctx.lineTo(s2.x, s2.y);
    ctx.lineTo(sc.x, sc.y);
    ctx.stroke();

    ctx.fillStyle = color;
    for (const pt of [s1, s2]) {
      ctx.beginPath();
      ctx.arc(pt.x, pt.y, 2.5, 0, Math.PI * 2);
      ctx.fill();
    }

    ctx.font = '600 11px ui-monospace, "JetBrains Mono", monospace';
    const tw = ctx.measureText(label).width;
    ctx.fillStyle = this.darkTheme ? 'rgba(13, 17, 23, 0.92)' : 'rgba(248, 250, 252, 0.94)';
    ctx.fillRect(sc.x - tw * 0.5 - 5, sc.y - 9, tw + 10, 17);
    ctx.fillStyle = color;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(label, sc.x, sc.y);
    ctx.restore();
  }

  private drawAngularDimension(
    ctx: CanvasRenderingContext2D,
    vertex: CadScenePointDto,
    r1: CadScenePointDto,
    r2: CadScenePointDto,
    label: string,
    color: string,
  ) {
    const sv = this.worldToScreen(vertex.x, vertex.y);
    const s1 = this.worldToScreen(r1.x, r1.y);
    const s2 = this.worldToScreen(r2.x, r2.y);
    const a1 = Math.atan2(r1.y - vertex.y, r1.x - vertex.x);
    const a2 = Math.atan2(r2.y - vertex.y, r2.x - vertex.x);
    const arcR = Math.max(18, Math.min(Math.hypot(s1.x - sv.x, s1.y - sv.y), Math.hypot(s2.x - sv.x, s2.y - sv.y)) * 0.55);

    let sweep = a2 - a1;
    while (sweep <= -Math.PI) sweep += Math.PI * 2;
    while (sweep > Math.PI) sweep -= Math.PI * 2;
    const mid = a1 + sweep * 0.5;

    ctx.save();
    ctx.setLineDash([]);
    ctx.strokeStyle = color;
    ctx.lineWidth = 1.15;
    ctx.beginPath();
    ctx.moveTo(sv.x, sv.y);
    ctx.lineTo(s1.x, s1.y);
    ctx.moveTo(sv.x, sv.y);
    ctx.lineTo(s2.x, s2.y);
    ctx.stroke();

    ctx.beginPath();
    ctx.arc(sv.x, sv.y, arcR, -a1, -(a1 + sweep), sweep > 0);
    ctx.stroke();

    const lx = sv.x + Math.cos(-mid) * (arcR + 14);
    const ly = sv.y + Math.sin(-mid) * (arcR + 14);
    ctx.font = '600 11px ui-monospace, "JetBrains Mono", monospace';
    const tw = ctx.measureText(label).width;
    ctx.fillStyle = this.darkTheme ? 'rgba(13, 17, 23, 0.92)' : 'rgba(248, 250, 252, 0.94)';
    ctx.fillRect(lx - tw * 0.5 - 5, ly - 9, tw + 10, 17);
    ctx.fillStyle = color;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(label, lx, ly);
    ctx.restore();
  }

  private drawSimpleDimension(
    ctx: CanvasRenderingContext2D,
    p1: CadScenePointDto,
    p2: CadScenePointDto,
    placement: CadScenePointDto,
    label: string,
    color: string,
  ) {
    const dx = p2.x - p1.x;
    const dy = p2.y - p1.y;
    const len = Math.hypot(dx, dy);
    if (len < 1e-6) return;
    const nx = -dy / len;
    const ny = dx / len;
    const offset = (placement.x - p1.x) * nx + (placement.y - p1.y) * ny;

    const d1 = this.worldToScreen(p1.x + nx * offset, p1.y + ny * offset);
    const d2 = this.worldToScreen(p2.x + nx * offset, p2.y + ny * offset);
    const s1 = this.worldToScreen(p1.x, p1.y);
    const s2 = this.worldToScreen(p2.x, p2.y);

    ctx.save();
    ctx.setLineDash([]);
    ctx.strokeStyle = color;
    ctx.lineWidth = 1.1;
    ctx.beginPath();
    ctx.moveTo(s1.x, s1.y);
    ctx.lineTo(d1.x, d1.y);
    ctx.moveTo(s2.x, s2.y);
    ctx.lineTo(d2.x, d2.y);
    ctx.moveTo(d1.x, d1.y);
    ctx.lineTo(d2.x, d2.y);
    ctx.stroke();

    ctx.fillStyle = color;
    for (const pt of [d1, d2]) {
      ctx.beginPath();
      ctx.arc(pt.x, pt.y, 2.5, 0, Math.PI * 2);
      ctx.fill();
    }

    const mx = (d1.x + d2.x) * 0.5;
    const my = (d1.y + d2.y) * 0.5;
    ctx.font = '600 11px ui-monospace, "JetBrains Mono", monospace';
    const tw = ctx.measureText(label).width;
    ctx.fillStyle = this.darkTheme ? 'rgba(13, 17, 23, 0.92)' : 'rgba(248, 250, 252, 0.94)';
    ctx.fillRect(mx - tw * 0.5 - 5, my - 9, tw + 10, 17);
    ctx.fillStyle = color;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(label, mx, my);
    ctx.restore();
  }

  private drawGripHandles(ctx: CanvasRenderingContext2D, e: CadSceneEntityDto) {
    const grips = getEntityGrips(e);
    ctx.save();
    ctx.setLineDash([]);
    ctx.strokeStyle = '#ffffff';
    ctx.lineWidth = 1.2;
    for (const g of grips) {
      const s = this.worldToScreen(g.x, g.y);
      ctx.fillStyle = g.kind === 'radius' ? '#fbbf24' : '#0ea5e9';
      ctx.fillRect(s.x - 4, s.y - 4, 8, 8);
      ctx.strokeRect(s.x - 4, s.y - 4, 8, 8);
    }
    ctx.restore();
  }

  private drawCommentPins(ctx: CanvasRenderingContext2D) {
    let pinNumber = 1;
    for (const c of this.comments) {
      if (c.worldX === null || c.worldX === undefined || c.worldY === null || c.worldY === undefined) continue;
      const s = this.worldToScreen(c.worldX, c.worldY);
      const isFocused = this.focusedCommentId === c.id;
      const bg = c.isResolved ? '#10b981' : '#f59e0b';

      ctx.save();
      ctx.setLineDash([]);
      if (isFocused) {
        ctx.strokeStyle = '#38bdf8';
        ctx.lineWidth = 3;
        ctx.beginPath();
        ctx.arc(s.x, s.y, 14, 0, Math.PI * 2);
        ctx.stroke();
      }
      ctx.fillStyle = bg;
      ctx.strokeStyle = '#090d14';
      ctx.lineWidth = 1.6;
      ctx.beginPath();
      ctx.arc(s.x, s.y, 10, 0, Math.PI * 2);
      ctx.fill();
      ctx.stroke();

      ctx.fillStyle = '#090d14';
      ctx.font = '700 10px ui-monospace, "JetBrains Mono", monospace';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillText(String(pinNumber++), s.x, s.y + 0.5);
      ctx.restore();
    }
  }

  private drawDraftPreview(ctx: CanvasRenderingContext2D) {
    const cur = { x: this.cursorWorld.x, y: this.cursorWorld.y };

    // Polar Tracking dashed green guide ray (F10)
    if (this.activePolarRay) {
      const sa = this.worldToScreen(this.activePolarRay.anchor.x, this.activePolarRay.anchor.y);
      const rad = (this.activePolarRay.angleDeg * Math.PI) / 180;
      const far = Math.max(this.cssWidth, this.cssHeight) * 2;
      ctx.save();
      ctx.strokeStyle = 'rgba(52, 211, 153, 0.78)';
      ctx.lineWidth = 1.1;
      ctx.setLineDash([6, 4]);
      ctx.beginPath();
      ctx.moveTo(sa.x, sa.y);
      ctx.lineTo(sa.x + Math.cos(rad) * far, sa.y - Math.sin(rad) * far);
      ctx.stroke();
      ctx.restore();
    }

    // Offset ghost preview
    if (this.tool === 'offset' && this.offsetSourceId !== null) {
      const src = this.entities.find((e) => e.id === this.offsetSourceId);
      if (src) {
        const preview = offsetEntityCopy(src, cur);
        if (preview) this.drawEntity(ctx, preview, '#38bdf8', 1.6, true);
      }
      return;
    }

    if (this.draftPoints.length === 0) return;
    const previewColor = '#38bdf8';

    // Modify tools live ghost previews!
    if ((this.tool === 'move' || this.tool === 'copy') && this.draftPoints.length === 1) {
      const dx = cur.x - this.draftPoints[0].x;
      const dy = cur.y - this.draftPoints[0].y;
      for (const id of this.selectedIds) {
        const src = this.entities.find((e) => e.id === id);
        if (src) this.drawEntity(ctx, translateEntityCopy(src, dx, dy), '#38bdf8', 1.5, true);
      }
      const a = this.worldToScreen(this.draftPoints[0].x, this.draftPoints[0].y);
      const b = this.worldToScreen(cur.x, cur.y);
      ctx.save();
      ctx.strokeStyle = '#fbbf24';
      ctx.setLineDash([4, 4]);
      ctx.beginPath();
      ctx.moveTo(a.x, a.y);
      ctx.lineTo(b.x, b.y);
      ctx.stroke();
      ctx.restore();
      this.drawHudBadge(ctx, b.x + 28, b.y - 16, `Δ ${Math.hypot(dx, dy).toFixed(1)}`);
      return;
    }

    if (this.tool === 'rotate' && this.draftPoints.length === 1) {
      const c = this.draftPoints[0];
      const rad = Math.atan2(cur.y - c.y, cur.x - c.x);
      for (const id of this.selectedIds) {
        const src = this.entities.find((e) => e.id === id);
        if (src) this.drawEntity(ctx, rotateEntityCopy(src, c.x, c.y, rad), '#38bdf8', 1.5, true);
      }
      const sc = this.worldToScreen(c.x, c.y);
      const sb = this.worldToScreen(cur.x, cur.y);
      this.drawHudBadge(ctx, sb.x + 28, sb.y - 16, `${((rad * 180) / Math.PI).toFixed(1)}°`);
      ctx.save();
      ctx.strokeStyle = '#fbbf24';
      ctx.setLineDash([4, 4]);
      ctx.beginPath();
      ctx.moveTo(sc.x, sc.y);
      ctx.lineTo(sb.x, sb.y);
      ctx.stroke();
      ctx.restore();
      return;
    }

    if (this.tool === 'mirror' && this.draftPoints.length === 1) {
      const a = this.draftPoints[0];
      for (const id of this.selectedIds) {
        const src = this.entities.find((e) => e.id === id);
        if (src) this.drawEntity(ctx, mirrorEntityCopy(src, a.x, a.y, cur.x, cur.y), '#34d399', 1.5, true);
      }
      const sa = this.worldToScreen(a.x, a.y);
      const sb = this.worldToScreen(cur.x, cur.y);
      ctx.save();
      ctx.strokeStyle = '#34d399';
      ctx.setLineDash([7, 4]);
      ctx.beginPath();
      ctx.moveTo(sa.x, sa.y);
      ctx.lineTo(sb.x, sb.y);
      ctx.stroke();
      ctx.restore();
      return;
    }

    if (this.tool === 'scale' && this.draftPoints.length === 2) {
      const c = this.draftPoints[0];
      const refD = Math.max(1e-4, Math.hypot(this.draftPoints[1].x - c.x, this.draftPoints[1].y - c.y));
      const factor = Math.max(0.05, Math.hypot(cur.x - c.x, cur.y - c.y) / refD);
      for (const id of this.selectedIds) {
        const src = this.entities.find((e) => e.id === id);
        if (src) this.drawEntity(ctx, scaleEntityCopy(src, c.x, c.y, factor), '#38bdf8', 1.5, true);
      }
      const sb = this.worldToScreen(cur.x, cur.y);
      this.drawHudBadge(ctx, sb.x + 28, sb.y - 16, `×${factor.toFixed(2)}`);
      return;
    }

    ctx.save();
    ctx.strokeStyle = previewColor;
    ctx.lineWidth = 1.6;
    ctx.setLineDash([6, 4]);

    if (this.tool === 'line') {
      const a = this.worldToScreen(this.draftPoints[0].x, this.draftPoints[0].y);
      const b = this.worldToScreen(cur.x, cur.y);
      ctx.beginPath();
      ctx.moveTo(a.x, a.y);
      ctx.lineTo(b.x, b.y);
      ctx.stroke();
      const d = Math.hypot(cur.x - this.draftPoints[0].x, cur.y - this.draftPoints[0].y);
      const ang = (Math.atan2(cur.y - this.draftPoints[0].y, cur.x - this.draftPoints[0].x) * 180) / Math.PI;
      this.drawHudBadge(ctx, (a.x + b.x) * 0.5, (a.y + b.y) * 0.5 - 16, `L ${d.toFixed(2)}  ${ang.toFixed(1)}°`);
    } else if (this.tool === 'polyline') {
      const pts = [...this.draftPoints, cur];
      ctx.beginPath();
      const p0 = this.worldToScreen(pts[0].x, pts[0].y);
      ctx.moveTo(p0.x, p0.y);
      for (let i = 1; i < pts.length; i++) {
        const pi = this.worldToScreen(pts[i].x, pts[i].y);
        ctx.lineTo(pi.x, pi.y);
      }
      ctx.stroke();
    } else if (this.tool === 'spline') {
      const pts = [...this.draftPoints, cur].map((p) => this.worldToScreen(p.x, p.y));
      this.buildSmoothSplinePath(ctx, pts, false);
      ctx.stroke();
    } else if (this.tool === 'dimangular') {
      if (this.draftPoints.length === 1) {
        const a = this.worldToScreen(this.draftPoints[0].x, this.draftPoints[0].y);
        const b = this.worldToScreen(cur.x, cur.y);
        ctx.beginPath();
        ctx.moveTo(a.x, a.y);
        ctx.lineTo(b.x, b.y);
        ctx.stroke();
      } else if (this.draftPoints.length === 2) {
        const v = this.draftPoints[0];
        const r1 = this.draftPoints[1];
        const a1 = Math.atan2(r1.y - v.y, r1.x - v.x);
        const a2 = Math.atan2(cur.y - v.y, cur.x - v.x);
        let diff = Math.abs(a2 - a1);
        if (diff > Math.PI) diff = Math.PI * 2 - diff;
        this.drawAngularDimension(ctx, v, r1, cur, `${((diff * 180) / Math.PI).toFixed(1)}°`, '#fbbf24');
      }
    } else if (this.tool === 'rectangle') {
      const a = this.draftPoints[0];
      const tl = this.worldToScreen(Math.min(a.x, cur.x), Math.max(a.y, cur.y));
      const w = Math.abs(cur.x - a.x);
      const h = Math.abs(cur.y - a.y);
      ctx.strokeRect(tl.x, tl.y, w * this.zoom, h * this.zoom);
      this.drawHudBadge(ctx, tl.x + w * this.zoom * 0.5, tl.y - 14, `${w.toFixed(1)} × ${h.toFixed(1)}`);
    } else if (this.tool === 'polygon') {
      const c = this.draftPoints[0];
      const preview = createRegularPolygonEntity(c, cur, this.polygonSides, this.getLayerById(this.activeLayerId), -1);
      if (preview && preview.points) {
        ctx.beginPath();
        const p0 = this.worldToScreen(preview.points[0].x, preview.points[0].y);
        ctx.moveTo(p0.x, p0.y);
        for (let i = 1; i < preview.points.length; i++) {
          const pi = this.worldToScreen(preview.points[i].x, preview.points[i].y);
          ctx.lineTo(pi.x, pi.y);
        }
        ctx.closePath();
        ctx.stroke();
        const r = Math.hypot(cur.x - c.x, cur.y - c.y);
        const sc = this.worldToScreen(c.x, c.y);
        this.drawHudBadge(ctx, sc.x, sc.y - 16, `${this.polygonSides}-gon  R ${r.toFixed(1)}`);
      }
    } else if (this.tool === 'circle') {
      const c = this.draftPoints[0];
      const sc = this.worldToScreen(c.x, c.y);
      const sp = this.worldToScreen(cur.x, cur.y);
      const r = Math.hypot(cur.x - c.x, cur.y - c.y);
      ctx.beginPath();
      ctx.arc(sc.x, sc.y, r * this.zoom, 0, Math.PI * 2);
      ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(sc.x, sc.y);
      ctx.lineTo(sp.x, sp.y);
      ctx.stroke();
      this.drawHudBadge(ctx, (sc.x + sp.x) * 0.5, (sc.y + sp.y) * 0.5 - 14, `R ${r.toFixed(2)} (Ø ${(r * 2).toFixed(2)})`);
    } else if (this.tool === 'ellipse') {
      const c = this.draftPoints[0];
      const sc = this.worldToScreen(c.x, c.y);
      const rx = this.draftPoints.length >= 2 ? Math.hypot(this.draftPoints[1].x - c.x, this.draftPoints[1].y - c.y) : Math.hypot(cur.x - c.x, cur.y - c.y);
      const ry = this.draftPoints.length >= 2 ? Math.hypot(cur.x - c.x, cur.y - c.y) : Math.max(1, rx * 0.55);
      ctx.beginPath();
      ctx.ellipse(sc.x, sc.y, Math.max(1, rx * this.zoom), Math.max(1, ry * this.zoom), 0, 0, Math.PI * 2);
      ctx.stroke();
      this.drawHudBadge(ctx, sc.x, sc.y - ry * this.zoom - 14, `Rx ${rx.toFixed(1)}  Ry ${ry.toFixed(1)}`);
    } else if (this.tool === 'arc') {
      if (this.draftPoints.length === 1) {
        const a = this.worldToScreen(this.draftPoints[0].x, this.draftPoints[0].y);
        const b = this.worldToScreen(cur.x, cur.y);
        ctx.beginPath();
        ctx.moveTo(a.x, a.y);
        ctx.lineTo(b.x, b.y);
        ctx.stroke();
      } else if (this.draftPoints.length === 2) {
        const arc = solveThreePointArc(this.draftPoints[0], this.draftPoints[1], cur);
        if (arc) {
          const sc = this.worldToScreen(arc.cx, arc.cy);
          ctx.beginPath();
          ctx.arc(sc.x, sc.y, arc.radius * this.zoom, -arc.startAngle, -(arc.startAngle + arc.sweepAngle), arc.sweepAngle > 0);
          ctx.stroke();
          this.drawHudBadge(ctx, sc.x, sc.y - 16, `R ${arc.radius.toFixed(2)}`);
        }
      }
    } else if (this.tool === 'dimension') {
      if (this.draftPoints.length === 1) {
        const a = this.worldToScreen(this.draftPoints[0].x, this.draftPoints[0].y);
        const b = this.worldToScreen(cur.x, cur.y);
        ctx.beginPath();
        ctx.moveTo(a.x, a.y);
        ctx.lineTo(b.x, b.y);
        ctx.stroke();
      } else if (this.draftPoints.length === 2) {
        ctx.setLineDash([]);
        const p1 = this.draftPoints[0];
        const p2 = this.draftPoints[1];
        this.drawSimpleDimension(ctx, p1, p2, cur, Math.hypot(p2.x - p1.x, p2.y - p1.y).toFixed(2), '#fbbf24');
      }
    }
    ctx.restore();
  }

  private drawMeasureOverlay(ctx: CanvasRenderingContext2D) {
    if (this.measurePoints.length === 0) return;

    if (this.tool === 'area') {
      const pts = [...this.measurePoints, { x: this.cursorWorld.x, y: this.cursorWorld.y }];
      const screenPts = pts.map((p) => this.worldToScreen(p.x, p.y));
      ctx.save();
      ctx.beginPath();
      ctx.moveTo(screenPts[0].x, screenPts[0].y);
      for (let i = 1; i < screenPts.length; i++) ctx.lineTo(screenPts[i].x, screenPts[i].y);
      if (screenPts.length >= 3) {
        ctx.closePath();
        ctx.fillStyle = 'rgba(251, 191, 36, 0.16)';
        ctx.fill();
      }
      ctx.strokeStyle = '#fbbf24';
      ctx.lineWidth = 1.8;
      ctx.setLineDash([5, 3]);
      ctx.stroke();
      ctx.setLineDash([]);
      ctx.fillStyle = '#fbbf24';
      for (const s of screenPts.slice(0, this.measurePoints.length)) {
        ctx.beginPath();
        ctx.arc(s.x, s.y, 4, 0, Math.PI * 2);
        ctx.fill();
      }
      if (this.measureSummary) {
        const cx = screenPts.reduce((acc, p) => acc + p.x, 0) / screenPts.length;
        const cy = screenPts.reduce((acc, p) => acc + p.y, 0) / screenPts.length;
        this.drawHudBadge(ctx, cx, cy, this.measureSummary);
      }
      ctx.restore();
      return;
    }

    const p1 = this.measurePoints[0];
    const p2 = this.measurePoints[1] ?? { x: this.cursorWorld.x, y: this.cursorWorld.y };
    const s1 = this.worldToScreen(p1.x, p1.y);
    const s2 = this.worldToScreen(p2.x, p2.y);

    ctx.save();
    ctx.strokeStyle = '#fbbf24';
    ctx.lineWidth = 1.8;
    ctx.setLineDash([5, 3]);
    ctx.beginPath();
    ctx.moveTo(s1.x, s1.y);
    ctx.lineTo(s2.x, s2.y);
    ctx.stroke();
    ctx.setLineDash([]);
    ctx.fillStyle = '#fbbf24';
    for (const s of [s1, s2]) {
      ctx.beginPath();
      ctx.arc(s.x, s.y, 4, 0, Math.PI * 2);
      ctx.fill();
    }
    const dist = Math.hypot(p2.x - p1.x, p2.y - p1.y);
    this.drawHudBadge(ctx, (s1.x + s2.x) * 0.5, (s1.y + s2.y) * 0.5 - 16, `Dist ${dist.toFixed(2)}`);
    ctx.restore();
  }

  private drawSnapMarker(ctx: CanvasRenderingContext2D) {
    if (this.cursorWorld.kind === 'none') return;
    const s = this.worldToScreen(this.cursorWorld.x, this.cursorWorld.y);
    ctx.save();
    ctx.lineWidth = 1.6;
    if (this.cursorWorld.kind === 'endpoint') {
      ctx.strokeStyle = '#fbbf24';
      ctx.strokeRect(s.x - 5, s.y - 5, 10, 10);
    } else if (this.cursorWorld.kind === 'midpoint') {
      ctx.strokeStyle = '#34d399';
      ctx.beginPath();
      ctx.moveTo(s.x, s.y - 6);
      ctx.lineTo(s.x + 6, s.y + 5);
      ctx.lineTo(s.x - 6, s.y + 5);
      ctx.closePath();
      ctx.stroke();
    } else if (this.cursorWorld.kind === 'center') {
      ctx.strokeStyle = '#38bdf8';
      ctx.beginPath();
      ctx.arc(s.x, s.y, 5.5, 0, Math.PI * 2);
      ctx.stroke();
    } else if (this.cursorWorld.kind === 'quadrant') {
      ctx.strokeStyle = '#f472b6';
      ctx.beginPath();
      ctx.moveTo(s.x, s.y - 6);
      ctx.lineTo(s.x + 6, s.y);
      ctx.lineTo(s.x, s.y + 6);
      ctx.lineTo(s.x - 6, s.y);
      ctx.closePath();
      ctx.stroke();
    } else if (this.cursorWorld.kind === 'intersection') {
      ctx.strokeStyle = '#fb923c';
      ctx.beginPath();
      ctx.moveTo(s.x - 5.5, s.y - 5.5);
      ctx.lineTo(s.x + 5.5, s.y + 5.5);
      ctx.moveTo(s.x + 5.5, s.y - 5.5);
      ctx.lineTo(s.x - 5.5, s.y + 5.5);
      ctx.stroke();
    } else if (this.cursorWorld.kind === 'perpendicular') {
      ctx.strokeStyle = '#34d399';
      ctx.beginPath();
      ctx.moveTo(s.x - 5, s.y + 5);
      ctx.lineTo(s.x + 5, s.y + 5);
      ctx.moveTo(s.x, s.y + 5);
      ctx.lineTo(s.x, s.y - 5);
      ctx.moveTo(s.x, s.y);
      ctx.lineTo(s.x + 4, s.y);
      ctx.lineTo(s.x + 4, s.y + 5);
      ctx.stroke();
    } else if (this.cursorWorld.kind === 'grid' && this.tool !== 'select') {
      ctx.strokeStyle = 'rgba(56, 189, 248, 0.65)';
      ctx.beginPath();
      ctx.moveTo(s.x - 4, s.y);
      ctx.lineTo(s.x + 4, s.y);
      ctx.moveTo(s.x, s.y - 4);
      ctx.lineTo(s.x, s.y + 4);
      ctx.stroke();
    }
    ctx.restore();
  }

  private drawCollaborators(ctx: CanvasRenderingContext2D) {
    let colorIdx = 0;
    for (const c of this.collaborators) {
      if (c.userId === this.currentUserId) continue;
      if (c.cursorWorldX === null || c.cursorWorldX === undefined || c.cursorWorldY === null || c.cursorWorldY === undefined) {
        continue;
      }
      const s = this.worldToScreen(c.cursorWorldX, c.cursorWorldY);
      const color = COLLAB_COLORS[colorIdx++ % COLLAB_COLORS.length];
      ctx.save();
      ctx.fillStyle = color;
      ctx.beginPath();
      ctx.moveTo(s.x, s.y);
      ctx.lineTo(s.x + 11, s.y + 5);
      ctx.lineTo(s.x + 5, s.y + 12);
      ctx.closePath();
      ctx.fill();

      const label = c.activeTool ? `${c.displayName} · ${c.activeTool}` : c.displayName;
      ctx.font = '600 11px "Segoe UI", system-ui, sans-serif';
      const w = ctx.measureText(label).width + 12;
      ctx.fillStyle = color;
      ctx.fillRect(s.x + 12, s.y + 8, w, 20);
      ctx.fillStyle = '#090d16';
      ctx.textBaseline = 'middle';
      ctx.fillText(label, s.x + 18, s.y + 18);
      ctx.restore();
    }
  }

  private drawHudBadge(ctx: CanvasRenderingContext2D, x: number, y: number, text: string) {
    ctx.save();
    ctx.setLineDash([]);
    ctx.font = '600 11px ui-monospace, "JetBrains Mono", monospace';
    const tw = ctx.measureText(text).width;
    ctx.fillStyle = 'rgba(15, 23, 42, 0.92)';
    ctx.strokeStyle = 'rgba(56, 189, 248, 0.65)';
    ctx.lineWidth = 1;
    ctx.fillRect(x - tw * 0.5 - 7, y - 10, tw + 14, 20);
    ctx.strokeRect(x - tw * 0.5 - 7, y - 10, tw + 14, 20);
    ctx.fillStyle = '#e2e8f0';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(text, x, y);
    ctx.restore();
  }

  // --- Helpers ---

  private pushUndo() {
    this.undoStack.push({
      entities: structuredClone(this.entities),
      layers: structuredClone(this.layers),
    });
    if (this.undoStack.length > 60) this.undoStack.shift();
    this.redoStack = [];
  }

  private getLayerById(id: number): CadSceneLayerDto {
    return this.layers.find((l) => l.id === id) ?? this.layers[0] ?? {
      id: 1,
      name: 'DefaultLayer',
      colorHex: '#4ade80',
      lineWeight: 0.25,
      isVisible: true,
      isLocked: false,
    };
  }

  private isLayerRenderable(layer: CadSceneLayerDto): boolean {
    return layer.isVisible !== false && layer.isFrozen !== true;
  }

  private logCommand(text: string, kind: 'cmd' | 'info' | 'warn' = 'info') {
    this.callbacks.onCommandMessage?.(text);
    this.callbacks.onCommandLog?.({ text, kind });
  }

  private computeDynamicInputState(): DynamicInputState {
    const hidden: DynamicInputState = {
      visible: false,
      screenX: this.cursorScreen.x,
      screenY: this.cursorScreen.y,
      prompt: '',
      mode: 'xy',
      primaryLabel: 'X',
      primaryValue: '0',
      tool: this.tool,
    };

    if (!this.dynamicInputEnabled || this.readOnly || !this.cursorInside) return hidden;
    if (this.tool === 'select' || this.tool === 'trim' || this.tool === 'extend' || this.tool === 'fillet' || this.tool === 'chamfer' || this.tool === 'matchprop' || this.tool === 'comment' || this.tool === 'hatch' || this.tool === 'dimradius' || this.tool === 'dimdiameter') {
      return hidden;
    }

    const cur = this.cursorWorld;
    const anchor = this.draftPoints[this.draftPoints.length - 1];

    if (this.tool === 'offset' && this.offsetSourceId !== null) {
      const src = this.entities.find((e) => e.id === this.offsetSourceId);
      let liveDist = 10;
      if (src?.kind === 'circle' && src.cx !== undefined && src.cy !== undefined && src.radius !== undefined) {
        liveDist = Math.abs(Math.hypot(cur.x - src.cx, cur.y - src.cy) - src.radius);
      } else if (src?.kind === 'line' && src.x1 !== undefined && src.y1 !== undefined && src.x2 !== undefined && src.y2 !== undefined) {
        liveDist = distPointToSegment(cur.x, cur.y, src.x1, src.y1, src.x2, src.y2);
      }
      return {
        visible: true,
        screenX: this.cursorScreen.x,
        screenY: this.cursorScreen.y,
        prompt: 'OFFSET: Specify distance',
        mode: 'distance',
        primaryLabel: 'D',
        primaryValue: liveDist.toFixed(1),
        tool: this.tool,
      };
    }

    if (this.tool === 'rotate' && anchor) {
      const deg = (Math.atan2(cur.y - anchor.y, cur.x - anchor.x) * 180) / Math.PI;
      return {
        visible: true,
        screenX: this.cursorScreen.x,
        screenY: this.cursorScreen.y,
        prompt: 'ROTATE: Specify angle',
        mode: 'angle',
        primaryLabel: '∠°',
        primaryValue: deg.toFixed(1),
        tool: this.tool,
      };
    }

    if (this.tool === 'scale' && anchor) {
      const factor = this.draftPoints.length >= 2
        ? Math.hypot(cur.x - anchor.x, cur.y - anchor.y) / Math.max(1e-3, Math.hypot(this.draftPoints[1].x - anchor.x, this.draftPoints[1].y - anchor.y))
        : 1.5;
      return {
        visible: true,
        screenX: this.cursorScreen.x,
        screenY: this.cursorScreen.y,
        prompt: 'SCALE: Specify factor',
        mode: 'factor',
        primaryLabel: '×',
        primaryValue: factor.toFixed(2),
        tool: this.tool,
      };
    }

    if (this.tool === 'rectangle' && anchor) {
      return {
        visible: true,
        screenX: this.cursorScreen.x,
        screenY: this.cursorScreen.y,
        prompt: 'RECTANGLE: Width × Height (Tab)',
        mode: 'rect',
        primaryLabel: 'W',
        primaryValue: Math.abs(cur.x - anchor.x).toFixed(1),
        secondaryLabel: 'H',
        secondaryValue: Math.abs(cur.y - anchor.y).toFixed(1),
        tool: this.tool,
      };
    }

    if ((this.tool === 'circle' || this.tool === 'polygon') && anchor) {
      const r = Math.hypot(cur.x - anchor.x, cur.y - anchor.y);
      return {
        visible: true,
        screenX: this.cursorScreen.x,
        screenY: this.cursorScreen.y,
        prompt: this.tool === 'polygon' ? `POLYGON (${this.polygonSides}): Radius` : 'CIRCLE: Specify radius',
        mode: 'radius',
        primaryLabel: 'R',
        primaryValue: r.toFixed(1),
        tool: this.tool,
      };
    }

    if (anchor && (this.tool === 'line' || this.tool === 'polyline' || this.tool === 'spline' || this.tool === 'move' || this.tool === 'copy' || this.tool === 'mirror' || this.tool === 'measure' || this.tool === 'area')) {
      const len = Math.hypot(cur.x - anchor.x, cur.y - anchor.y);
      const deg = (Math.atan2(cur.y - anchor.y, cur.x - anchor.x) * 180) / Math.PI;
      return {
        visible: true,
        screenX: this.cursorScreen.x,
        screenY: this.cursorScreen.y,
        prompt: `${this.tool.toUpperCase()}: Length & Angle (Tab)`,
        mode: 'polar',
        primaryLabel: 'L',
        primaryValue: len.toFixed(1),
        secondaryLabel: '∠°',
        secondaryValue: deg.toFixed(1),
        tool: this.tool,
      };
    }

    return {
      visible: true,
      screenX: this.cursorScreen.x,
      screenY: this.cursorScreen.y,
      prompt: `${this.tool.toUpperCase()}: Specify point (Tab)`,
      mode: 'xy',
      primaryLabel: 'X',
      primaryValue: cur.x.toFixed(1),
      secondaryLabel: 'Y',
      secondaryValue: cur.y.toFixed(1),
      tool: this.tool,
    };
  }

  private emitDynamicInput() {
    this.callbacks.onDynamicInputChanged?.(this.computeDynamicInputState());
  }

  private isEntityLocked(entity: CadSceneEntityDto): boolean {
    return Boolean(entity.isLocked || this.getLayerById(entity.layerId).isLocked);
  }

  private resolveEntityColor(entity: CadSceneEntityDto, layer: CadSceneLayerDto): string {
    const raw = entity.useLayerColor ? layer.colorHex : entity.colorHex || layer.colorHex;
    if (!this.darkTheme && (raw.toLowerCase() === '#ffffff' || raw.toLowerCase() === '#e2e8f0')) {
      return '#0f172a';
    }
    if (this.darkTheme && (raw.toLowerCase() === '#000000' || raw.toLowerCase() === '#0f172a')) {
      return '#e2e8f0';
    }
    return raw;
  }

  private computeEntityBounds(e: CadSceneEntityDto): CadSceneBoundsDto | null {
    switch (e.kind) {
      case 'line':
        if (e.x1 === undefined || e.y1 === undefined || e.x2 === undefined || e.y2 === undefined) return null;
        return { minX: Math.min(e.x1, e.x2), minY: Math.min(e.y1, e.y2), maxX: Math.max(e.x1, e.x2), maxY: Math.max(e.y1, e.y2) };
      case 'circle':
      case 'arc':
        if (e.cx === undefined || e.cy === undefined || e.radius === undefined) return null;
        return { minX: e.cx - e.radius, minY: e.cy - e.radius, maxX: e.cx + e.radius, maxY: e.cy + e.radius };
      case 'ellipse':
        if (e.cx === undefined || e.cy === undefined || e.radiusX === undefined || e.radiusY === undefined) return null;
        const r = Math.max(e.radiusX, e.radiusY);
        return { minX: e.cx - r, minY: e.cy - r, maxX: e.cx + r, maxY: e.cy + r };
      case 'rectangle':
        if (e.x === undefined || e.y === undefined || e.width === undefined || e.height === undefined) return null;
        return { minX: e.x, minY: e.y, maxX: e.x + e.width, maxY: e.y + e.height };
      case 'polyline':
      case 'curve':
      case 'spline': {
        if (!e.points || e.points.length === 0) return null;
        let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
        for (const p of e.points) {
          minX = Math.min(minX, p.x);
          minY = Math.min(minY, p.y);
          maxX = Math.max(maxX, p.x);
          maxY = Math.max(maxY, p.y);
        }
        return { minX, minY, maxX, maxY };
      }
      case 'text': {
        if (e.x === undefined || e.y === undefined) return null;
        const h = e.textHeight || 10;
        const w = Math.max(h, (e.text?.length || 1) * h * 0.65);
        return { minX: e.x, minY: e.y, maxX: e.x + w, maxY: e.y + h };
      }
      case 'dimension': {
        if (e.x1 === undefined || e.y1 === undefined || e.x2 === undefined || e.y2 === undefined) return null;
        const px = e.px ?? e.x1;
        const py = e.py ?? e.y1;
        return {
          minX: Math.min(e.x1, e.x2, px),
          minY: Math.min(e.y1, e.y2, py),
          maxX: Math.max(e.x1, e.x2, px),
          maxY: Math.max(e.y1, e.y2, py),
        };
      }
      default:
        return null;
    }
  }

  private emitSelection() {
    this.callbacks.onSelectionChanged?.(Array.from(this.selectedIds));
    this.emitStatus();
  }

  private emitStatus() {
    this.callbacks.onStatusChanged?.({
      worldX: this.cursorWorld.x,
      worldY: this.cursorWorld.y,
      zoom: this.zoom,
      snapKind: this.cursorWorld.kind,
      tool: this.tool,
      entityCount: this.entities.length,
      selectedCount: this.selectedIds.size,
      canUndo: this.undoStack.length > 0,
      canRedo: this.redoStack.length > 0,
      measureSummary: this.measureSummary,
      isLayerIsolated: this.preIsolateVisibility !== null,
      dynamicInputEnabled: this.dynamicInputEnabled,
      orthoEnabled: this.orthoEnabled,
      polarEnabled: this.polarEnabled,
      polarIncrementDeg: this.polarIncrementDeg,
      snapEnabled: this.snapEnabled,
      gridVisible: this.showGrid,
      hasClipboard: Boolean(localStorage.getItem('d2dcad_clipboard_v1')),
    });
  }

  private emitAll() {
    this.callbacks.onSceneChanged?.(structuredClone(this.entities), structuredClone(this.layers), this.dirty);
    this.emitSelection();
  }
}

function computeScreenBounds(pts: { x: number; y: number }[]) {
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  for (const p of pts) {
    if (p.x < minX) minX = p.x;
    if (p.y < minY) minY = p.y;
    if (p.x > maxX) maxX = p.x;
    if (p.y > maxY) maxY = p.y;
  }
  return { minX, minY, maxX, maxY };
}

function distPointToSegment(px: number, py: number, x1: number, y1: number, x2: number, y2: number): number {
  const dx = x2 - x1;
  const dy = y2 - y1;
  const lenSq = dx * dx + dy * dy;
  if (lenSq < 1e-12) return Math.hypot(px - x1, py - y1);
  const t = Math.min(1, Math.max(0, ((px - x1) * dx + (py - y1) * dy) / lenSq));
  return Math.hypot(px - (x1 + t * dx), py - (y1 + t * dy));
}

function normalizeAngle(a: number): number {
  const twoPi = Math.PI * 2;
  let res = a % twoPi;
  if (res < 0) res += twoPi;
  return res;
}

function isAngleInSweep(angle: number, start: number, sweep: number): boolean {
  const a = normalizeAngle(angle);
  const s = normalizeAngle(start);
  if (sweep > 0) return normalizeAngle(a - s) <= sweep + 1e-4;
  return normalizeAngle(s - a) <= -sweep + 1e-4;
}

function solveThreePointArc(
  p1: CadScenePointDto,
  p2: CadScenePointDto,
  p3: CadScenePointDto,
): { cx: number; cy: number; radius: number; startAngle: number; sweepAngle: number } | null {
  const d = 2 * (p1.x * (p2.y - p3.y) + p2.x * (p3.y - p1.y) + p3.x * (p1.y - p2.y));
  if (Math.abs(d) < 1e-6) return null;

  const p1Sq = p1.x * p1.x + p1.y * p1.y;
  const p2Sq = p2.x * p2.x + p2.y * p2.y;
  const p3Sq = p3.x * p3.x + p3.y * p3.y;

  const cx = (p1Sq * (p2.y - p3.y) + p2Sq * (p3.y - p1.y) + p3Sq * (p1.y - p2.y)) / d;
  const cy = (p1Sq * (p3.x - p2.x) + p2Sq * (p1.x - p3.x) + p3Sq * (p2.x - p1.x)) / d;
  const radius = Math.hypot(p1.x - cx, p1.y - cy);
  if (!Number.isFinite(radius) || radius < 1e-4 || radius > 1e7) return null;

  const a1 = Math.atan2(p1.y - cy, p1.x - cx);
  const a2 = Math.atan2(p2.y - cy, p2.x - cx);
  const a3 = Math.atan2(p3.y - cy, p3.x - cx);

  const ccw13 = normalizeAngle(a3 - a1);
  const ccw12 = normalizeAngle(a2 - a1);
  const sweep = ccw12 <= ccw13 ? ccw13 : -(Math.PI * 2 - ccw13);
  return { cx, cy, radius, startAngle: a1, sweepAngle: sweep };
}
