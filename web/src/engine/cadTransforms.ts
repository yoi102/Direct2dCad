import type { CadSceneEntityDto, CadScenePointDto } from '../types/api';

export interface EntityGrip {
  index: number;
  x: number;
  y: number;
  kind: 'move' | 'stretch' | 'radius';
}

export interface EntityMetricRow {
  label: string;
  value: string;
}

export function translateEntityCopy(e: CadSceneEntityDto, dx: number, dy: number): CadSceneEntityDto {
  const copy = structuredClone(e);
  if (copy.x1 !== undefined) copy.x1 += dx;
  if (copy.y1 !== undefined) copy.y1 += dy;
  if (copy.x2 !== undefined) copy.x2 += dx;
  if (copy.y2 !== undefined) copy.y2 += dy;
  if (copy.cx !== undefined) copy.cx += dx;
  if (copy.cy !== undefined) copy.cy += dy;
  if (copy.x !== undefined) copy.x += dx;
  if (copy.y !== undefined) copy.y += dy;
  if (copy.px !== undefined) copy.px += dx;
  if (copy.py !== undefined) copy.py += dy;
  if (copy.points) copy.points = copy.points.map((p) => ({ x: p.x + dx, y: p.y + dy }));
  if (copy.segments) {
    copy.segments = copy.segments.map((s) => ({
      x1: s.x1 + dx,
      y1: s.y1 + dy,
      x2: s.x2 + dx,
      y2: s.y2 + dy,
    }));
  }
  return copy;
}

function rotatePoint(x: number, y: number, cx: number, cy: number, rad: number): CadScenePointDto {
  const cos = Math.cos(rad);
  const sin = Math.sin(rad);
  const dx = x - cx;
  const dy = y - cy;
  return { x: cx + dx * cos - dy * sin, y: cy + dx * sin + dy * cos };
}

export function rotateEntityCopy(e: CadSceneEntityDto, cx: number, cy: number, rad: number): CadSceneEntityDto {
  const copy = structuredClone(e);
  if (copy.kind === 'line' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const p1 = rotatePoint(copy.x1, copy.y1, cx, cy, rad);
    const p2 = rotatePoint(copy.x2, copy.y2, cx, cy, rad);
    copy.x1 = p1.x;
    copy.y1 = p1.y;
    copy.x2 = p2.x;
    copy.y2 = p2.y;
  } else if (copy.kind === 'circle' && copy.cx !== undefined && copy.cy !== undefined) {
    const p = rotatePoint(copy.cx, copy.cy, cx, cy, rad);
    copy.cx = p.x;
    copy.cy = p.y;
  } else if (copy.kind === 'arc' && copy.cx !== undefined && copy.cy !== undefined && copy.startAngle !== undefined) {
    const p = rotatePoint(copy.cx, copy.cy, cx, cy, rad);
    copy.cx = p.x;
    copy.cy = p.y;
    copy.startAngle += rad;
  } else if (copy.kind === 'ellipse' && copy.cx !== undefined && copy.cy !== undefined) {
    const p = rotatePoint(copy.cx, copy.cy, cx, cy, rad);
    copy.cx = p.x;
    copy.cy = p.y;
    copy.rotation = (copy.rotation ?? 0) + rad;
  } else if (copy.kind === 'rectangle' && copy.x !== undefined && copy.y !== undefined && copy.width !== undefined && copy.height !== undefined) {
    const midX = copy.x + copy.width * 0.5;
    const midY = copy.y + copy.height * 0.5;
    const nextMid = rotatePoint(midX, midY, cx, cy, rad);
    copy.x = nextMid.x - copy.width * 0.5;
    copy.y = nextMid.y - copy.height * 0.5;
    copy.rotation = (copy.rotation ?? 0) + rad;
  } else if ((copy.kind === 'polyline' || copy.kind === 'spline' || copy.kind === 'curve') && copy.points) {
    copy.points = copy.points.map((p) => rotatePoint(p.x, p.y, cx, cy, rad));
  } else if (copy.kind === 'text' && copy.x !== undefined && copy.y !== undefined) {
    const p = rotatePoint(copy.x, copy.y, cx, cy, rad);
    copy.x = p.x;
    copy.y = p.y;
    copy.rotation = (copy.rotation ?? 0) + rad;
  } else if (copy.kind === 'dimension' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const p1 = rotatePoint(copy.x1, copy.y1, cx, cy, rad);
    const p2 = rotatePoint(copy.x2, copy.y2, cx, cy, rad);
    copy.x1 = p1.x;
    copy.y1 = p1.y;
    copy.x2 = p2.x;
    copy.y2 = p2.y;
    if (copy.px !== undefined && copy.py !== undefined) {
      const pp = rotatePoint(copy.px, copy.py, cx, cy, rad);
      copy.px = pp.x;
      copy.py = pp.y;
    }
    copy.segments = undefined;
  }
  return copy;
}

function mirrorPoint(x: number, y: number, ax1: number, ay1: number, ax2: number, ay2: number): CadScenePointDto {
  const dx = ax2 - ax1;
  const dy = ay2 - ay1;
  const lenSq = dx * dx + dy * dy;
  if (lenSq < 1e-12) return { x, y };
  const t = ((x - ax1) * dx + (y - ay1) * dy) / lenSq;
  const projX = ax1 + t * dx;
  const projY = ay1 + t * dy;
  return { x: 2 * projX - x, y: 2 * projY - y };
}

export function mirrorEntityCopy(
  e: CadSceneEntityDto,
  ax1: number,
  ay1: number,
  ax2: number,
  ay2: number,
): CadSceneEntityDto {
  const copy = structuredClone(e);
  const axisAngle = Math.atan2(ay2 - ay1, ax2 - ax1);

  if (copy.kind === 'line' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const p1 = mirrorPoint(copy.x1, copy.y1, ax1, ay1, ax2, ay2);
    const p2 = mirrorPoint(copy.x2, copy.y2, ax1, ay1, ax2, ay2);
    copy.x1 = p1.x;
    copy.y1 = p1.y;
    copy.x2 = p2.x;
    copy.y2 = p2.y;
  } else if (copy.kind === 'circle' && copy.cx !== undefined && copy.cy !== undefined) {
    const p = mirrorPoint(copy.cx, copy.cy, ax1, ay1, ax2, ay2);
    copy.cx = p.x;
    copy.cy = p.y;
  } else if (copy.kind === 'arc' && copy.cx !== undefined && copy.cy !== undefined && copy.startAngle !== undefined && copy.sweepAngle !== undefined) {
    const p = mirrorPoint(copy.cx, copy.cy, ax1, ay1, ax2, ay2);
    copy.cx = p.x;
    copy.cy = p.y;
    copy.startAngle = 2 * axisAngle - copy.startAngle;
    copy.sweepAngle = -copy.sweepAngle;
  } else if (copy.kind === 'ellipse' && copy.cx !== undefined && copy.cy !== undefined) {
    const p = mirrorPoint(copy.cx, copy.cy, ax1, ay1, ax2, ay2);
    copy.cx = p.x;
    copy.cy = p.y;
    copy.rotation = 2 * axisAngle - (copy.rotation ?? 0);
  } else if (copy.kind === 'rectangle' && copy.x !== undefined && copy.y !== undefined && copy.width !== undefined && copy.height !== undefined) {
    const midX = copy.x + copy.width * 0.5;
    const midY = copy.y + copy.height * 0.5;
    const nextMid = mirrorPoint(midX, midY, ax1, ay1, ax2, ay2);
    copy.x = nextMid.x - copy.width * 0.5;
    copy.y = nextMid.y - copy.height * 0.5;
    copy.rotation = 2 * axisAngle - (copy.rotation ?? 0);
  } else if ((copy.kind === 'polyline' || copy.kind === 'spline' || copy.kind === 'curve') && copy.points) {
    copy.points = copy.points.map((p) => mirrorPoint(p.x, p.y, ax1, ay1, ax2, ay2));
  } else if (copy.kind === 'text' && copy.x !== undefined && copy.y !== undefined) {
    const p = mirrorPoint(copy.x, copy.y, ax1, ay1, ax2, ay2);
    copy.x = p.x;
    copy.y = p.y;
  } else if (copy.kind === 'dimension' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const p1 = mirrorPoint(copy.x1, copy.y1, ax1, ay1, ax2, ay2);
    const p2 = mirrorPoint(copy.x2, copy.y2, ax1, ay1, ax2, ay2);
    copy.x1 = p1.x;
    copy.y1 = p1.y;
    copy.x2 = p2.x;
    copy.y2 = p2.y;
    if (copy.px !== undefined && copy.py !== undefined) {
      const pp = mirrorPoint(copy.px, copy.py, ax1, ay1, ax2, ay2);
      copy.px = pp.x;
      copy.py = pp.y;
    }
    copy.segments = undefined;
  }
  return copy;
}

function scalePoint(x: number, y: number, cx: number, cy: number, factor: number): CadScenePointDto {
  return { x: cx + (x - cx) * factor, y: cy + (y - cy) * factor };
}

export function scaleEntityCopy(e: CadSceneEntityDto, cx: number, cy: number, rawFactor: number): CadSceneEntityDto {
  const factor = Math.max(0.01, Math.min(1000, rawFactor));
  const copy = structuredClone(e);
  if (copy.kind === 'line' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const p1 = scalePoint(copy.x1, copy.y1, cx, cy, factor);
    const p2 = scalePoint(copy.x2, copy.y2, cx, cy, factor);
    copy.x1 = p1.x;
    copy.y1 = p1.y;
    copy.x2 = p2.x;
    copy.y2 = p2.y;
  } else if ((copy.kind === 'circle' || copy.kind === 'arc') && copy.cx !== undefined && copy.cy !== undefined && copy.radius !== undefined) {
    const p = scalePoint(copy.cx, copy.cy, cx, cy, factor);
    copy.cx = p.x;
    copy.cy = p.y;
    copy.radius = Math.max(0.1, copy.radius * factor);
  } else if (copy.kind === 'ellipse' && copy.cx !== undefined && copy.cy !== undefined && copy.radiusX !== undefined && copy.radiusY !== undefined) {
    const p = scalePoint(copy.cx, copy.cy, cx, cy, factor);
    copy.cx = p.x;
    copy.cy = p.y;
    copy.radiusX = Math.max(0.1, copy.radiusX * factor);
    copy.radiusY = Math.max(0.1, copy.radiusY * factor);
  } else if (copy.kind === 'rectangle' && copy.x !== undefined && copy.y !== undefined && copy.width !== undefined && copy.height !== undefined) {
    const p = scalePoint(copy.x, copy.y, cx, cy, factor);
    copy.x = p.x;
    copy.y = p.y;
    copy.width = Math.max(0.1, copy.width * factor);
    copy.height = Math.max(0.1, copy.height * factor);
  } else if ((copy.kind === 'polyline' || copy.kind === 'spline' || copy.kind === 'curve') && copy.points) {
    copy.points = copy.points.map((p) => scalePoint(p.x, p.y, cx, cy, factor));
  } else if (copy.kind === 'text' && copy.x !== undefined && copy.y !== undefined) {
    const p = scalePoint(copy.x, copy.y, cx, cy, factor);
    copy.x = p.x;
    copy.y = p.y;
    if (copy.textHeight !== undefined) copy.textHeight = Math.max(1, copy.textHeight * factor);
  } else if (copy.kind === 'dimension' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const p1 = scalePoint(copy.x1, copy.y1, cx, cy, factor);
    const p2 = scalePoint(copy.x2, copy.y2, cx, cy, factor);
    copy.x1 = p1.x;
    copy.y1 = p1.y;
    copy.x2 = p2.x;
    copy.y2 = p2.y;
    if (copy.px !== undefined && copy.py !== undefined) {
      const pp = scalePoint(copy.px, copy.py, cx, cy, factor);
      copy.px = pp.x;
      copy.py = pp.y;
    }
    const len = Math.hypot(p2.x - p1.x, p2.y - p1.y);
    copy.measurement = len;
    copy.displayText = len.toFixed(2);
    copy.segments = undefined;
  }
  return copy;
}

export function offsetEntityCopy(
  e: CadSceneEntityDto,
  sidePoint: CadScenePointDto,
  explicitDistance?: number,
): CadSceneEntityDto | null {
  const copy = structuredClone(e);
  if (copy.kind === 'line' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    const dx = copy.x2 - copy.x1;
    const dy = copy.y2 - copy.y1;
    const len = Math.hypot(dx, dy);
    if (len < 1e-6) return null;
    const nx = -dy / len;
    const ny = dx / len;
    const signed = (sidePoint.x - copy.x1) * nx + (sidePoint.y - copy.y1) * ny;
    const dist = explicitDistance !== undefined ? Math.sign(signed || 1) * Math.abs(explicitDistance) : signed;
    if (Math.abs(dist) < 1e-4) return null;
    copy.x1 += nx * dist;
    copy.y1 += ny * dist;
    copy.x2 += nx * dist;
    copy.y2 += ny * dist;
    return copy;
  }
  if ((copy.kind === 'circle' || copy.kind === 'arc') && copy.cx !== undefined && copy.cy !== undefined && copy.radius !== undefined) {
    const cursorDist = Math.hypot(sidePoint.x - copy.cx, sidePoint.y - copy.cy);
    const delta =
      explicitDistance !== undefined
        ? (cursorDist >= copy.radius ? 1 : -1) * Math.abs(explicitDistance)
        : cursorDist - copy.radius;
    const nextR = copy.radius + delta;
    if (nextR <= 0.1) return null;
    copy.radius = nextR;
    return copy;
  }
  if (copy.kind === 'rectangle' && copy.x !== undefined && copy.y !== undefined && copy.width !== undefined && copy.height !== undefined) {
    const inside =
      sidePoint.x >= copy.x &&
      sidePoint.x <= copy.x + copy.width &&
      sidePoint.y >= copy.y &&
      sidePoint.y <= copy.y + copy.height;
    const dLeft = Math.abs(sidePoint.x - copy.x);
    const dRight = Math.abs(sidePoint.x - (copy.x + copy.width));
    const dBottom = Math.abs(sidePoint.y - copy.y);
    const dTop = Math.abs(sidePoint.y - (copy.y + copy.height));
    const rawDist = explicitDistance !== undefined ? Math.abs(explicitDistance) : Math.min(dLeft, dRight, dBottom, dTop);
    const delta = inside ? -rawDist : rawDist;
    const nextW = copy.width + delta * 2;
    const nextH = copy.height + delta * 2;
    if (nextW <= 0.1 || nextH <= 0.1) return null;
    copy.x -= delta;
    copy.y -= delta;
    copy.width = nextW;
    copy.height = nextH;
    return copy;
  }
  if (copy.kind === 'polyline' && copy.points && copy.points.length >= 2) {
    const p0 = copy.points[0];
    const p1 = copy.points[1];
    const dx = p1.x - p0.x;
    const dy = p1.y - p0.y;
    const len = Math.hypot(dx, dy);
    if (len < 1e-6) return null;
    const nx = -dy / len;
    const ny = dx / len;
    const signed = (sidePoint.x - p0.x) * nx + (sidePoint.y - p0.y) * ny;
    const dist = explicitDistance !== undefined ? Math.sign(signed || 1) * Math.abs(explicitDistance) : signed;
    copy.points = copy.points.map((p) => ({ x: p.x + nx * dist, y: p.y + ny * dist }));
    return copy;
  }
  return null;
}

export function getEntityGrips(e: CadSceneEntityDto): EntityGrip[] {
  if (e.kind === 'line' && e.x1 !== undefined && e.y1 !== undefined && e.x2 !== undefined && e.y2 !== undefined) {
    return [
      { index: 0, x: e.x1, y: e.y1, kind: 'stretch' },
      { index: 1, x: (e.x1 + e.x2) * 0.5, y: (e.y1 + e.y2) * 0.5, kind: 'move' },
      { index: 2, x: e.x2, y: e.y2, kind: 'stretch' },
    ];
  }
  if (e.kind === 'circle' && e.cx !== undefined && e.cy !== undefined && e.radius !== undefined) {
    return [
      { index: 0, x: e.cx, y: e.cy, kind: 'move' },
      { index: 1, x: e.cx + e.radius, y: e.cy, kind: 'radius' },
      { index: 2, x: e.cx, y: e.cy + e.radius, kind: 'radius' },
    ];
  }
  if (e.kind === 'arc' && e.cx !== undefined && e.cy !== undefined && e.radius !== undefined && e.startAngle !== undefined && e.sweepAngle !== undefined) {
    return [
      { index: 0, x: e.cx, y: e.cy, kind: 'move' },
      { index: 1, x: e.cx + Math.cos(e.startAngle) * e.radius, y: e.cy + Math.sin(e.startAngle) * e.radius, kind: 'radius' },
      { index: 2, x: e.cx + Math.cos(e.startAngle + e.sweepAngle) * e.radius, y: e.cy + Math.sin(e.startAngle + e.sweepAngle) * e.radius, kind: 'radius' },
    ];
  }
  if (e.kind === 'rectangle' && e.x !== undefined && e.y !== undefined && e.width !== undefined && e.height !== undefined) {
    return [
      { index: 0, x: e.x, y: e.y, kind: 'stretch' },
      { index: 1, x: e.x + e.width, y: e.y, kind: 'stretch' },
      { index: 2, x: e.x + e.width, y: e.y + e.height, kind: 'stretch' },
      { index: 3, x: e.x, y: e.y + e.height, kind: 'stretch' },
    ];
  }
  if (e.kind === 'ellipse' && e.cx !== undefined && e.cy !== undefined && e.radiusX !== undefined && e.radiusY !== undefined) {
    return [
      { index: 0, x: e.cx, y: e.cy, kind: 'move' },
      { index: 1, x: e.cx + e.radiusX, y: e.cy, kind: 'radius' },
      { index: 2, x: e.cx, y: e.cy + e.radiusY, kind: 'radius' },
    ];
  }
  if ((e.kind === 'polyline' || e.kind === 'spline') && e.points) {
    return e.points.slice(0, 20).map((p, index) => ({ index, x: p.x, y: p.y, kind: 'stretch' }));
  }
  if (e.kind === 'text' && e.x !== undefined && e.y !== undefined) {
    return [{ index: 0, x: e.x, y: e.y, kind: 'move' }];
  }
  return [];
}

export function applyEntityGripDrag(
  orig: CadSceneEntityDto,
  gripIndex: number,
  targetX: number,
  targetY: number,
): CadSceneEntityDto {
  const copy = structuredClone(orig);
  if (copy.kind === 'line' && copy.x1 !== undefined && copy.y1 !== undefined && copy.x2 !== undefined && copy.y2 !== undefined) {
    if (gripIndex === 0) {
      copy.x1 = targetX;
      copy.y1 = targetY;
    } else if (gripIndex === 2) {
      copy.x2 = targetX;
      copy.y2 = targetY;
    } else if (gripIndex === 1) {
      const mx = (copy.x1 + copy.x2) * 0.5;
      const my = (copy.y1 + copy.y2) * 0.5;
      return translateEntityCopy(copy, targetX - mx, targetY - my);
    }
  } else if (copy.kind === 'circle' && copy.cx !== undefined && copy.cy !== undefined) {
    if (gripIndex === 0) {
      copy.cx = targetX;
      copy.cy = targetY;
    } else {
      copy.radius = Math.max(0.5, Math.hypot(targetX - copy.cx, targetY - copy.cy));
    }
  } else if (copy.kind === 'arc' && copy.cx !== undefined && copy.cy !== undefined && copy.startAngle !== undefined && copy.sweepAngle !== undefined) {
    if (gripIndex === 0) {
      copy.cx = targetX;
      copy.cy = targetY;
    } else {
      copy.radius = Math.max(0.5, Math.hypot(targetX - copy.cx, targetY - copy.cy));
    }
  } else if (copy.kind === 'rectangle' && copy.x !== undefined && copy.y !== undefined && copy.width !== undefined && copy.height !== undefined) {
    const left = copy.x;
    const bottom = copy.y;
    const right = copy.x + copy.width;
    const top = copy.y + copy.height;
    let ax = left;
    let ay = bottom;
    if (gripIndex === 0) {
      ax = right;
      ay = top;
    } else if (gripIndex === 1) {
      ax = left;
      ay = top;
    } else if (gripIndex === 2) {
      ax = left;
      ay = bottom;
    } else if (gripIndex === 3) {
      ax = right;
      ay = bottom;
    }
    copy.x = Math.min(ax, targetX);
    copy.y = Math.min(ay, targetY);
    copy.width = Math.max(0.5, Math.abs(targetX - ax));
    copy.height = Math.max(0.5, Math.abs(targetY - ay));
  } else if (copy.kind === 'ellipse' && copy.cx !== undefined && copy.cy !== undefined) {
    if (gripIndex === 0) {
      copy.cx = targetX;
      copy.cy = targetY;
    } else if (gripIndex === 1) {
      copy.radiusX = Math.max(0.5, Math.abs(targetX - copy.cx));
    } else if (gripIndex === 2) {
      copy.radiusY = Math.max(0.5, Math.abs(targetY - copy.cy));
    }
  } else if ((copy.kind === 'polyline' || copy.kind === 'spline') && copy.points && gripIndex >= 0 && gripIndex < copy.points.length) {
    copy.points[gripIndex] = { x: targetX, y: targetY };
  } else if (copy.kind === 'text' && copy.x !== undefined && copy.y !== undefined) {
    copy.x = targetX;
    copy.y = targetY;
  }
  return copy;
}

export function computeEntityMetrics(e: CadSceneEntityDto): EntityMetricRow[] {
  if (e.kind === 'line' && e.x1 !== undefined && e.y1 !== undefined && e.x2 !== undefined && e.y2 !== undefined) {
    const dx = e.x2 - e.x1;
    const dy = e.y2 - e.y1;
    return [
      { label: 'Length', value: Math.hypot(dx, dy).toFixed(2) },
      { label: 'Angle', value: `${((Math.atan2(dy, dx) * 180) / Math.PI).toFixed(1)}°` },
    ];
  }
  if (e.kind === 'circle' && e.radius !== undefined) {
    return [
      { label: 'Diameter', value: (e.radius * 2).toFixed(2) },
      { label: 'Circumference', value: (Math.PI * 2 * e.radius).toFixed(2) },
      { label: 'Area', value: (Math.PI * e.radius * e.radius).toFixed(2) },
    ];
  }
  if (e.kind === 'arc' && e.radius !== undefined && e.sweepAngle !== undefined) {
    return [
      { label: 'Arc Length', value: (e.radius * Math.abs(e.sweepAngle)).toFixed(2) },
      { label: 'Sweep', value: `${((e.sweepAngle * 180) / Math.PI).toFixed(1)}°` },
    ];
  }
  if (e.kind === 'rectangle' && e.width !== undefined && e.height !== undefined) {
    return [
      { label: 'Perimeter', value: (2 * (e.width + e.height)).toFixed(2) },
      { label: 'Area', value: (e.width * e.height).toFixed(2) },
    ];
  }
  if ((e.kind === 'polyline' || e.kind === 'spline') && e.points && e.points.length >= 2) {
    let total = 0;
    for (let i = 0; i < e.points.length - 1; i++) {
      total += Math.hypot(e.points[i + 1].x - e.points[i].x, e.points[i + 1].y - e.points[i].y);
    }
    if (e.closed && e.points.length > 2) {
      total += Math.hypot(e.points[0].x - e.points[e.points.length - 1].x, e.points[0].y - e.points[e.points.length - 1].y);
    }
    return [
      { label: 'Vertices', value: String(e.points.length) },
      { label: 'Length', value: total.toFixed(2) },
    ];
  }
  return [];
}
