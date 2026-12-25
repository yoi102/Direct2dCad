import type {
  CadSceneBoundsDto,
  CadSceneEntityDto,
  CadSceneLayerDto,
  CadScenePointDto,
  DrawingCommentDto,
  DrawingPresenceDto,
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

export type CadTool =
  | 'select'
  | 'line'
  | 'polyline'
  | 'rectangle'
  | 'circle'
  | 'arc'
  | 'ellipse'
  | 'text'
  | 'dimension'
  | 'measure'
  | 'move'
  | 'copy'
  | 'rotate'
  | 'mirror'
  | 'offset'
  | 'scale'
  | 'comment';

export type SnapKind = 'none' | 'endpoint' | 'midpoint' | 'center' | 'quadrant' | 'grid';

export interface SnapResult {
  x: number;
  y: number;
  kind: SnapKind;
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

  // Interactive drafting / modify state
  private draftPoints: CadScenePointDto[] = [];
  private offsetSourceId: number | null = null;
  private cursorWorld: SnapResult = { x: 0, y: 0, kind: 'none' };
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
    this.requestRedraw();
  }

  setSnapEnabled(enabled: boolean) {
    this.snapEnabled = enabled;
    this.requestRedraw();
  }

  setOrthoEnabled(enabled: boolean) {
    this.orthoEnabled = enabled;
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
      this.callbacks.onCommandMessage?.(`Select at least one entity before running ${tool.toUpperCase()}.`);
      return;
    }
    this.tool = tool;
    this.draftPoints = [];
    this.offsetSourceId = null;
    if (tool !== 'measure') {
      this.measurePoints = [];
      this.measureSummary = null;
    }
    this.canvas.style.cursor = tool === 'select' ? 'default' : 'crosshair';
    this.callbacks.onToolChanged?.(tool);
    if (tool === 'move') this.callbacks.onCommandMessage?.('MOVE: Specify base point');
    else if (tool === 'copy') this.callbacks.onCommandMessage?.('COPY: Specify base point');
    else if (tool === 'rotate') this.callbacks.onCommandMessage?.('ROTATE: Specify center point (then angle or 2nd point)');
    else if (tool === 'mirror') this.callbacks.onCommandMessage?.('MIRROR: Specify first point of mirror axis');
    else if (tool === 'offset') this.callbacks.onCommandMessage?.('OFFSET: Click entity to offset, then click offset side or type distance');
    else if (tool === 'scale') this.callbacks.onCommandMessage?.('SCALE: Specify base point (then scale factor or reference)');
    else if (tool === 'comment') this.callbacks.onCommandMessage?.('COMMENT: Click canvas location to drop a review pin');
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
    this.emitAll();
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

  addLayer(name: string, colorHex: string) {
    if (this.readOnly) return;
    this.pushUndo();
    const maxId = this.layers.reduce((m, l) => Math.max(m, l.id), 0);
    const created: CadSceneLayerDto = {
      id: maxId + 1,
      name: name.trim() || `Layer ${maxId + 1}`,
      colorHex: colorHex || '#38bdf8',
      lineWeight: 0.25,
      isVisible: true,
      isLocked: false,
    };
    this.layers.push(created);
    this.activeLayerId = created.id;
    this.dirty = true;
    this.emitAll();
    this.requestRedraw();
    return created;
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
        if (!layer.isVisible || entity.isVisible === false) continue;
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
    const upper = input.toUpperCase();

    const shortcuts: Record<string, CadTool> = {
      V: 'select',
      SELECT: 'select',
      L: 'line',
      LINE: 'line',
      P: 'polyline',
      PL: 'polyline',
      POLYLINE: 'polyline',
      R: 'rectangle',
      REC: 'rectangle',
      RECT: 'rectangle',
      C: 'circle',
      CIRCLE: 'circle',
      A: 'arc',
      ARC: 'arc',
      E: 'ellipse',
      ELLIPSE: 'ellipse',
      T: 'text',
      TEXT: 'text',
      D: 'dimension',
      DIM: 'dimension',
      I: 'measure',
      DIST: 'measure',
      MEASURE: 'measure',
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
      CM: 'comment',
      COMMENT: 'comment',
    };

    if (upper === 'C' && this.tool === 'polyline' && this.draftPoints.length >= 3) {
      this.commitPolyline(true);
      this.callbacks.onCommandMessage?.('Closed polyline.');
      return;
    }
    if (upper in shortcuts) {
      this.setTool(shortcuts[upper]);
      return;
    }
    if (upper === 'FIT' || upper === 'Z' || upper === 'ZE' || upper === 'ZOOM') {
      this.zoomToFit();
      this.callbacks.onCommandMessage?.('Zoomed to fit extents.');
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

    // Numeric parameter shortcuts for active tools (circle radius, rotate degrees, scale factor, offset distance)
    const singleNum = Number(input);
    if (Number.isFinite(singleNum)) {
      if (this.tool === 'circle' && this.draftPoints.length === 1 && singleNum > 0) {
        const c = this.draftPoints[0];
        this.commitDraftPoint({ x: c.x + singleNum, y: c.y });
        this.callbacks.onCommandMessage?.(`Circle radius ${singleNum}`);
        return;
      }
      if (this.tool === 'rotate' && this.draftPoints.length === 1) {
        const rad = (singleNum * Math.PI) / 180;
        this.applyRotateSelected(this.draftPoints[0], rad);
        this.callbacks.onCommandMessage?.(`Rotated ${singleNum}°`);
        return;
      }
      if (this.tool === 'scale' && this.draftPoints.length === 1 && singleNum > 0) {
        this.applyScaleSelected(this.draftPoints[0], singleNum);
        this.callbacks.onCommandMessage?.(`Scaled ×${singleNum}`);
        return;
      }
      if (this.tool === 'offset' && this.offsetSourceId !== null && singleNum > 0) {
        this.applyOffsetEntity(this.offsetSourceId, { x: this.cursorWorld.x, y: this.cursorWorld.y }, singleNum);
        this.callbacks.onCommandMessage?.(`Offset by ${singleNum}`);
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
      this.callbacks.onCommandMessage?.(`Point @${dist}<${deg}°`);
      return;
    }
    const rel = input.match(/^@\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)$/);
    if (rel) {
      const base = this.draftPoints[this.draftPoints.length - 1] ?? { x: 0, y: 0 };
      this.commitDraftPoint({ x: base.x + Number(rel[1]), y: base.y + Number(rel[2]) });
      this.callbacks.onCommandMessage?.(`Relative point @${rel[1]},${rel[2]}`);
      return;
    }
    const abs = input.match(/^(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)$/);
    if (abs) {
      this.commitDraftPoint({ x: Number(abs[1]), y: Number(abs[2]) });
      this.callbacks.onCommandMessage?.(`Point (${abs[1]}, ${abs[2]})`);
      return;
    }

    this.callbacks.onCommandMessage?.(`Unknown command: ${input}`);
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

    // Right click finishes polyline or cancels active draft/modify
    if (e.button === 2) {
      e.preventDefault();
      if (this.tool === 'polyline' && this.draftPoints.length >= 2) {
        this.commitPolyline(false);
      } else if (this.draftPoints.length > 0 || this.offsetSourceId !== null) {
        this.draftPoints = [];
        this.offsetSourceId = null;
      } else if (this.measurePoints.length > 0) {
        this.measurePoints = [];
        this.measureSummary = null;
      } else {
        this.setTool('select');
      }
      this.emitStatus();
      this.requestRedraw();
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

    this.emitStatus();
    this.requestRedraw();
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

    if (e.key === 'Escape') {
      this.draftPoints = [];
      this.offsetSourceId = null;
      this.measurePoints = [];
      this.measureSummary = null;
      if (this.tool !== 'select') this.setTool('select');
      else {
        this.selectedIds.clear();
        this.emitSelection();
      }
      this.requestRedraw();
      return;
    }
    if (e.key === 'Enter' && this.tool === 'polyline' && this.draftPoints.length >= 2) {
      this.commitPolyline(false);
      return;
    }
    if ((e.key === 'Delete' || e.key === 'Backspace') && this.selectedIds.size > 0) {
      e.preventDefault();
      this.deleteSelected();
      return;
    }
    if (e.key === 'F8') {
      e.preventDefault();
      this.orthoEnabled = !this.orthoEnabled;
      this.emitStatus();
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
        else this.setTool('circle');
      } else if (k === 'a') this.setTool('arc');
      else if (k === 'e') this.setTool('ellipse');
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

    if (this.tool === 'polyline') {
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
    this.entities.push({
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
    });
    this.dirty = true;
    this.draftPoints = [];
    this.emitAll();
    this.requestRedraw();
  }

  // --- OSnap & Ortho ---

  private resolveCursorWorld(sx: number, sy: number): SnapResult {
    let raw = this.screenToWorld(sx, sy);

    const anchor = this.draftPoints[this.draftPoints.length - 1] ?? this.measurePoints[this.measurePoints.length - 1];
    if (anchor && (this.orthoEnabled || this.shiftHeld) && this.tool !== 'select') {
      const dx = raw.x - anchor.x;
      const dy = raw.y - anchor.y;
      if (Math.abs(dx) >= Math.abs(dy)) raw = { x: raw.x, y: anchor.y };
      else raw = { x: anchor.x, y: raw.y };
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

    for (const ent of this.entities) {
      if (this.activeGripDrag && ent.id === this.activeGripDrag.entityId) continue;
      const layer = this.getLayerById(ent.layerId);
      if (!layer.isVisible || ent.isVisible === false) continue;
      if (ent.kind === 'line' && ent.x1 !== undefined && ent.y1 !== undefined && ent.x2 !== undefined && ent.y2 !== undefined) {
        consider(ent.x1, ent.y1, 'endpoint');
        consider(ent.x2, ent.y2, 'endpoint');
        consider((ent.x1 + ent.x2) * 0.5, (ent.y1 + ent.y2) * 0.5, 'midpoint');
      } else if (ent.kind === 'circle' && ent.cx !== undefined && ent.cy !== undefined && ent.radius !== undefined) {
        consider(ent.cx, ent.cy, 'center');
        consider(ent.cx + ent.radius, ent.cy, 'quadrant');
        consider(ent.cx - ent.radius, ent.cy, 'quadrant');
        consider(ent.cx, ent.cy + ent.radius, 'quadrant');
        consider(ent.cx, ent.cy - ent.radius, 'quadrant');
      } else if (ent.kind === 'arc' && ent.cx !== undefined && ent.cy !== undefined && ent.radius !== undefined && ent.startAngle !== undefined && ent.sweepAngle !== undefined) {
        consider(ent.cx, ent.cy, 'center');
        consider(ent.cx + Math.cos(ent.startAngle) * ent.radius, ent.cy + Math.sin(ent.startAngle) * ent.radius, 'endpoint');
        const end = ent.startAngle + ent.sweepAngle;
        consider(ent.cx + Math.cos(end) * ent.radius, ent.cy + Math.sin(end) * ent.radius, 'endpoint');
      } else if (ent.kind === 'rectangle' && ent.x !== undefined && ent.y !== undefined && ent.width !== undefined && ent.height !== undefined) {
        const x1 = ent.x;
        const y1 = ent.y;
        const x2 = x1 + ent.width;
        const y2 = y1 + ent.height;
        consider(x1, y1, 'endpoint');
        consider(x2, y1, 'endpoint');
        consider(x2, y2, 'endpoint');
        consider(x1, y2, 'endpoint');
        consider((x1 + x2) * 0.5, (y1 + y2) * 0.5, 'center');
      } else if ((ent.kind === 'polyline' || ent.kind === 'curve') && ent.points) {
        for (let i = 0; i < ent.points.length; i++) {
          const p = ent.points[i];
          consider(p.x, p.y, 'endpoint');
          if (i + 1 < ent.points.length) {
            const q = ent.points[i + 1];
            consider((p.x + q.x) * 0.5, (p.y + q.y) * 0.5, 'midpoint');
          }
        }
      }
    }

    if (best) return best;

    const step = this.computeGridStep();
    const gx = Math.round(raw.x / step) * step;
    const gy = Math.round(raw.y / step) * step;
    if (Math.hypot(gx - raw.x, gy - raw.y) <= 7 / this.zoom) {
      return { x: gx, y: gy, kind: 'grid' };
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
      if (!layer.isVisible || ent.isVisible === false) continue;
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
      case 'curve': {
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
      if (!layer.isVisible || entity.isVisible === false) continue;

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
        ctx.beginPath();
        ctx.arc(c.x, c.y, Math.max(0.5, e.radius * this.zoom), 0, Math.PI * 2);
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
          ctx.strokeRect(-sw * 0.5, -sh * 0.5, sw, sh);
        } else {
          ctx.strokeRect(tl.x, tl.y, sw, sh);
        }
        break;
      }
      case 'ellipse': {
        if (e.cx === undefined || e.cy === undefined || e.radiusX === undefined || e.radiusY === undefined) break;
        const c = this.worldToScreen(e.cx, e.cy);
        ctx.beginPath();
        ctx.ellipse(c.x, c.y, Math.max(0.5, e.radiusX * this.zoom), Math.max(0.5, e.radiusY * this.zoom), -(e.rotation || 0), 0, Math.PI * 2);
        ctx.stroke();
        break;
      }
      case 'polyline':
      case 'curve': {
        const pts = e.points;
        if (!pts || pts.length < 2) break;
        ctx.beginPath();
        const p0 = this.worldToScreen(pts[0].x, pts[0].y);
        ctx.moveTo(p0.x, p0.y);
        for (let i = 1; i < pts.length; i++) {
          const pi = this.worldToScreen(pts[i].x, pts[i].y);
          ctx.lineTo(pi.x, pi.y);
        }
        if (e.closed) ctx.closePath();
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
    } else if (this.tool === 'rectangle') {
      const a = this.draftPoints[0];
      const tl = this.worldToScreen(Math.min(a.x, cur.x), Math.max(a.y, cur.y));
      const w = Math.abs(cur.x - a.x);
      const h = Math.abs(cur.y - a.y);
      ctx.strokeRect(tl.x, tl.y, w * this.zoom, h * this.zoom);
      this.drawHudBadge(ctx, tl.x + w * this.zoom * 0.5, tl.y - 14, `${w.toFixed(1)} × ${h.toFixed(1)}`);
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
      case 'curve': {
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
    });
  }

  private emitAll() {
    this.callbacks.onSceneChanged?.(structuredClone(this.entities), structuredClone(this.layers), this.dirty);
    this.emitSelection();
  }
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
