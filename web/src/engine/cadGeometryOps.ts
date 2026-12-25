import type { CadSceneEntityDto, CadSceneLayerDto, CadScenePointDto } from '../types/api';
import { rotateEntityCopy, translateEntityCopy } from './cadTransforms';

interface Segment2D {
  x1: number;
  y1: number;
  x2: number;
  y2: number;
}

const EPS = 1e-6;

export function extractEntitySegments(e: CadSceneEntityDto): Segment2D[] {
  if (e.kind === 'line' && e.x1 !== undefined && e.y1 !== undefined && e.x2 !== undefined && e.y2 !== undefined) {
    return [{ x1: e.x1, y1: e.y1, x2: e.x2, y2: e.y2 }];
  }
  if (e.kind === 'rectangle' && e.x !== undefined && e.y !== undefined && e.width !== undefined && e.height !== undefined) {
    const x1 = e.x;
    const y1 = e.y;
    const x2 = x1 + e.width;
    const y2 = y1 + e.height;
    return [
      { x1, y1, x2, y2: y1 },
      { x1: x2, y1, x2, y2 },
      { x1: x2, y1: y2, x2: x1, y2 },
      { x1, y1: y2, x2: x1, y2: y1 },
    ];
  }
  if ((e.kind === 'polyline' || e.kind === 'curve') && e.points && e.points.length >= 2) {
    const segs: Segment2D[] = [];
    for (let i = 0; i < e.points.length - 1; i++) {
      segs.push({ x1: e.points[i].x, y1: e.points[i].y, x2: e.points[i + 1].x, y2: e.points[i + 1].y });
    }
    if (e.closed && e.points.length > 2) {
      const last = e.points[e.points.length - 1];
      const first = e.points[0];
      segs.push({ x1: last.x, y1: last.y, x2: first.x, y2: first.y });
    }
    return segs;
  }
  return [];
}

/** Infinite line (p1->p2) intersection with infinite line (p3->p4): returns parameters (t, u) and point. */
export function intersectInfiniteLines(
  x1: number,
  y1: number,
  x2: number,
  y2: number,
  x3: number,
  y3: number,
  x4: number,
  y4: number,
): { x: number; y: number; t: number; u: number } | null {
  const dx1 = x2 - x1;
  const dy1 = y2 - y1;
  const dx2 = x4 - x3;
  const dy2 = y4 - y3;
  const denom = dx1 * dy2 - dy1 * dx2;
  if (Math.abs(denom) < 1e-9) return null;
  const t = ((x3 - x1) * dy2 - (y3 - y1) * dx2) / denom;
  const u = ((x3 - x1) * dy1 - (y3 - y1) * dx1) / denom;
  return { x: x1 + t * dx1, y: y1 + t * dy1, t, u };
}

/** Infinite line (x1,y1)->(x2,y2) intersections with circle (cx,cy,r): returns parameter t values. */
export function intersectLineCircleParams(
  x1: number,
  y1: number,
  x2: number,
  y2: number,
  cx: number,
  cy: number,
  r: number,
): number[] {
  const dx = x2 - x1;
  const dy = y2 - y1;
  const fx = x1 - cx;
  const fy = y1 - cy;
  const a = dx * dx + dy * dy;
  if (a < 1e-12) return [];
  const b = 2 * (fx * dx + fy * dy);
  const c = fx * fx + fy * fy - r * r;
  const disc = b * b - 4 * a * c;
  if (disc < -1e-7) return [];
  if (Math.abs(disc) <= 1e-7) return [-b / (2 * a)];
  const sqrtD = Math.sqrt(Math.max(0, disc));
  return [(-b - sqrtD) / (2 * a), (-b + sqrtD) / (2 * a)];
}

function isAngleOnArc(angle: number, start: number, sweep: number): boolean {
  const twoPi = Math.PI * 2;
  const norm = (a: number) => ((a % twoPi) + twoPi) % twoPi;
  if (sweep >= 0) {
    const diff = norm(angle - start);
    return diff <= sweep + 1e-5;
  }
  const diff = norm(start - angle);
  return diff <= -sweep + 1e-5;
}

/** Find all intersection points between entities near a cursor radius for Intersection OSNAP. */
export function findNearbyIntersections(
  entities: CadSceneEntityDto[],
  cx: number,
  cy: number,
  radius: number,
): CadScenePointDto[] {
  const segs: { seg: Segment2D; ownerId: number }[] = [];
  const circles: { cx: number; cy: number; r: number; ownerId: number; start?: number; sweep?: number }[] = [];

  for (const e of entities) {
    if (e.isVisible === false) continue;
    for (const seg of extractEntitySegments(e)) {
      const minX = Math.min(seg.x1, seg.x2) - radius;
      const maxX = Math.max(seg.x1, seg.x2) + radius;
      const minY = Math.min(seg.y1, seg.y2) - radius;
      const maxY = Math.max(seg.y1, seg.y2) + radius;
      if (cx >= minX && cx <= maxX && cy >= minY && cy <= maxY) {
        segs.push({ seg, ownerId: e.id });
      }
    }
    if ((e.kind === 'circle' || e.kind === 'arc') && e.cx !== undefined && e.cy !== undefined && e.radius !== undefined) {
      if (Math.abs(Math.hypot(cx - e.cx, cy - e.cy) - e.radius) <= radius * 2.5) {
        circles.push({ cx: e.cx, cy: e.cy, r: e.radius, ownerId: e.id, start: e.startAngle, sweep: e.sweepAngle });
      }
    }
  }

  const hits: CadScenePointDto[] = [];
  // Segment-Segment
  for (let i = 0; i < segs.length; i++) {
    for (let j = i + 1; j < segs.length; j++) {
      if (segs[i].ownerId === segs[j].ownerId) continue;
      const s1 = segs[i].seg;
      const s2 = segs[j].seg;
      const hit = intersectInfiniteLines(s1.x1, s1.y1, s1.x2, s1.y2, s2.x1, s2.y1, s2.x2, s2.y2);
      if (hit && hit.t >= -1e-4 && hit.t <= 1 + 1e-4 && hit.u >= -1e-4 && hit.u <= 1 + 1e-4) {
        if (Math.hypot(hit.x - cx, hit.y - cy) <= radius) hits.push({ x: hit.x, y: hit.y });
      }
    }
  }
  // Segment-Circle/Arc
  for (const sItem of segs) {
    const s = sItem.seg;
    for (const c of circles) {
      const ts = intersectLineCircleParams(s.x1, s.y1, s.x2, s.y2, c.cx, c.cy, c.r);
      for (const t of ts) {
        if (t < -1e-4 || t > 1 + 1e-4) continue;
        const x = s.x1 + t * (s.x2 - s.x1);
        const y = s.y1 + t * (s.y2 - s.y1);
        if (c.start !== undefined && c.sweep !== undefined) {
          if (!isAngleOnArc(Math.atan2(y - c.cy, x - c.cx), c.start, c.sweep)) continue;
        }
        if (Math.hypot(x - cx, y - cy) <= radius) hits.push({ x, y });
      }
    }
  }
  return hits;
}

/** Perpendicular foot from `anchor` onto a segment/circle/arc entity for Perpendicular OSNAP. */
export function findPerpendicularPoint(anchor: CadScenePointDto, entity: CadSceneEntityDto): CadScenePointDto | null {
  if (entity.kind === 'line' && entity.x1 !== undefined && entity.y1 !== undefined && entity.x2 !== undefined && entity.y2 !== undefined) {
    const dx = entity.x2 - entity.x1;
    const dy = entity.y2 - entity.y1;
    const lenSq = dx * dx + dy * dy;
    if (lenSq < 1e-9) return null;
    const t = ((anchor.x - entity.x1) * dx + (anchor.y - entity.y1) * dy) / lenSq;
    if (t < 0 || t > 1) return null;
    return { x: entity.x1 + t * dx, y: entity.y1 + t * dy };
  }
  if (entity.kind === 'circle' && entity.cx !== undefined && entity.cy !== undefined && entity.radius !== undefined) {
    const dx = anchor.x - entity.cx;
    const dy = anchor.y - entity.cy;
    const d = Math.hypot(dx, dy);
    if (d < 1e-6) return null;
    return { x: entity.cx + (dx / d) * entity.radius, y: entity.cy + (dy / d) * entity.radius };
  }
  return null;
}

/** Collect all parameter t in (0, 1) where `seg` intersects any other entity in `allEntities`. */
function collectSegmentCutParams(seg: Segment2D, excludeId: number, allEntities: CadSceneEntityDto[]): number[] {
  const params: number[] = [];
  for (const other of allEntities) {
    if (other.id === excludeId || other.isVisible === false) continue;
    for (const oSeg of extractEntitySegments(other)) {
      const hit = intersectInfiniteLines(seg.x1, seg.y1, seg.x2, seg.y2, oSeg.x1, oSeg.y1, oSeg.x2, oSeg.y2);
      if (hit && hit.t > 1e-4 && hit.t < 1 - 1e-4 && hit.u >= -1e-4 && hit.u <= 1 + 1e-4) {
        params.push(hit.t);
      }
    }
    if ((other.kind === 'circle' || other.kind === 'arc') && other.cx !== undefined && other.cy !== undefined && other.radius !== undefined) {
      const ts = intersectLineCircleParams(seg.x1, seg.y1, seg.x2, seg.y2, other.cx, other.cy, other.radius);
      for (const t of ts) {
        if (t <= 1e-4 || t >= 1 - 1e-4) continue;
        const px = seg.x1 + t * (seg.x2 - seg.x1);
        const py = seg.y1 + t * (seg.y2 - seg.y1);
        if (other.kind === 'arc' && other.startAngle !== undefined && other.sweepAngle !== undefined) {
          if (!isAngleOnArc(Math.atan2(py - other.cy, px - other.cx), other.startAngle, other.sweepAngle)) continue;
        }
        params.push(t);
      }
    }
  }
  params.sort((a, b) => a - b);
  return params;
}

/**
 * TRIM (TR): trims the clicked segment of a line (or exploded edge of rectangle/polyline) between the
 * two nearest cutting intersections. Returns replacement entities (0, 1, or 2 entities), or null if no cut exists.
 */
export function trimEntityAtPoint(
  target: CadSceneEntityDto,
  allEntities: CadSceneEntityDto[],
  clickWorld: CadScenePointDto,
  nextId: () => number,
): CadSceneEntityDto[] | null {
  if (target.kind === 'line' && target.x1 !== undefined && target.y1 !== undefined && target.x2 !== undefined && target.y2 !== undefined) {
    const seg: Segment2D = { x1: target.x1, y1: target.y1, x2: target.x2, y2: target.y2 };
    const cuts = collectSegmentCutParams(seg, target.id, allEntities);
    if (cuts.length === 0) return null;

    const dx = seg.x2 - seg.x1;
    const dy = seg.y2 - seg.y1;
    const lenSq = dx * dx + dy * dy;
    if (lenSq < 1e-9) return null;
    const clickT = Math.max(0, Math.min(1, ((clickWorld.x - seg.x1) * dx + (clickWorld.y - seg.y1) * dy) / lenSq));

    let leftT = 0;
    let rightT = 1;
    for (const c of cuts) {
      if (c <= clickT) leftT = c;
      else {
        rightT = c;
        break;
      }
    }

    const result: CadSceneEntityDto[] = [];
    if (leftT > 1e-4) {
      const a = structuredClone(target);
      a.x2 = seg.x1 + leftT * dx;
      a.y2 = seg.y1 + leftT * dy;
      result.push(a);
    }
    if (rightT < 1 - 1e-4) {
      const b = structuredClone(target);
      b.id = result.length === 0 ? target.id : nextId();
      b.x1 = seg.x1 + rightT * dx;
      b.y1 = seg.y1 + rightT * dy;
      result.push(b);
    }
    return result;
  }

  // Circle trimmed into an arc between the two intersections flanking click angle
  if (target.kind === 'circle' && target.cx !== undefined && target.cy !== undefined && target.radius !== undefined) {
    const angles: number[] = [];
    for (const other of allEntities) {
      if (other.id === target.id || other.isVisible === false) continue;
      for (const oSeg of extractEntitySegments(other)) {
        const ts = intersectLineCircleParams(oSeg.x1, oSeg.y1, oSeg.x2, oSeg.y2, target.cx, target.cy, target.radius);
        for (const t of ts) {
          if (t < -1e-4 || t > 1 + 1e-4) continue;
          const x = oSeg.x1 + t * (oSeg.x2 - oSeg.x1);
          const y = oSeg.y1 + t * (oSeg.y2 - oSeg.y1);
          angles.push(((Math.atan2(y - target.cy, x - target.cx) % (Math.PI * 2)) + Math.PI * 2) % (Math.PI * 2));
        }
      }
    }
    angles.sort((a, b) => a - b);
    const unique: number[] = [];
    for (const a of angles) {
      if (unique.length === 0 || Math.abs(a - unique[unique.length - 1]) > 1e-3) unique.push(a);
    }
    if (unique.length < 2) return null;

    const clickAng = ((Math.atan2(clickWorld.y - target.cy, clickWorld.x - target.cx) % (Math.PI * 2)) + Math.PI * 2) % (Math.PI * 2);
    let idx = unique.findIndex((a) => a > clickAng);
    if (idx === -1) idx = 0;
    const prevIdx = (idx - 1 + unique.length) % unique.length;
    const startCut = unique[idx];
    const endCut = unique[prevIdx];
    const sweep = ((endCut - startCut) % (Math.PI * 2) + Math.PI * 2) % (Math.PI * 2);
    if (sweep < 1e-3) return null;

    return [
      {
        ...structuredClone(target),
        kind: 'arc',
        startAngle: startCut,
        sweepAngle: sweep,
      },
    ];
  }

  return null;
}

/**
 * EXTEND (EX): extends the clicked end of a line to the nearest intersection with any other boundary entity.
 */
export function extendEntityAtPoint(
  target: CadSceneEntityDto,
  allEntities: CadSceneEntityDto[],
  clickWorld: CadScenePointDto,
): CadSceneEntityDto | null {
  if (target.kind !== 'line' || target.x1 === undefined || target.y1 === undefined || target.x2 === undefined || target.y2 === undefined) {
    return null;
  }
  const d1 = Math.hypot(clickWorld.x - target.x1, clickWorld.y - target.y1);
  const d2 = Math.hypot(clickWorld.x - target.x2, clickWorld.y - target.y2);
  const extendEnd = d2 <= d1;

  const ox = extendEnd ? target.x1 : target.x2;
  const oy = extendEnd ? target.y1 : target.y2;
  const ex = extendEnd ? target.x2 : target.x1;
  const ey = extendEnd ? target.y2 : target.y1;

  let bestT = Infinity;
  for (const other of allEntities) {
    if (other.id === target.id || other.isVisible === false) continue;
    for (const oSeg of extractEntitySegments(other)) {
      const hit = intersectInfiniteLines(ox, oy, ex, ey, oSeg.x1, oSeg.y1, oSeg.x2, oSeg.y2);
      if (hit && hit.t > 1 + 1e-4 && hit.u >= -1e-4 && hit.u <= 1 + 1e-4 && hit.t < bestT) {
        bestT = hit.t;
      }
    }
    if ((other.kind === 'circle' || other.kind === 'arc') && other.cx !== undefined && other.cy !== undefined && other.radius !== undefined) {
      const ts = intersectLineCircleParams(ox, oy, ex, ey, other.cx, other.cy, other.radius);
      for (const t of ts) {
        if (t <= 1 + 1e-4 || t >= bestT) continue;
        const px = ox + t * (ex - ox);
        const py = oy + t * (ey - oy);
        if (other.kind === 'arc' && other.startAngle !== undefined && other.sweepAngle !== undefined) {
          if (!isAngleOnArc(Math.atan2(py - other.cy, px - other.cx), other.startAngle, other.sweepAngle)) continue;
        }
        bestT = t;
      }
    }
  }

  if (!Number.isFinite(bestT)) return null;
  const nx = ox + bestT * (ex - ox);
  const ny = oy + bestT * (ey - oy);
  const updated = structuredClone(target);
  if (extendEnd) {
    updated.x2 = nx;
    updated.y2 = ny;
  } else {
    updated.x1 = nx;
    updated.y1 = ny;
  }
  return updated;
}

/**
 * FILLET (F): joins two lines with a tangent circular arc of `radius` (or sharp corner when radius === 0).
 */
export function filletTwoLines(
  lineA: CadSceneEntityDto,
  lineB: CadSceneEntityDto,
  radius: number,
  layer: CadSceneLayerDto,
  nextId: () => number,
): { updatedA: CadSceneEntityDto; updatedB: CadSceneEntityDto; arc: CadSceneEntityDto | null } | null {
  if (
    lineA.kind !== 'line' || lineB.kind !== 'line' ||
    lineA.x1 === undefined || lineA.y1 === undefined || lineA.x2 === undefined || lineA.y2 === undefined ||
    lineB.x1 === undefined || lineB.y1 === undefined || lineB.x2 === undefined || lineB.y2 === undefined
  ) {
    return null;
  }

  const corner = intersectInfiniteLines(lineA.x1, lineA.y1, lineA.x2, lineA.y2, lineB.x1, lineB.y1, lineB.x2, lineB.y2);
  if (!corner) return null;

  // Keep the far end of each line away from the corner
  const keepA1 = Math.hypot(lineA.x1 - corner.x, lineA.y1 - corner.y) >= Math.hypot(lineA.x2 - corner.x, lineA.y2 - corner.y);
  const farA = keepA1 ? { x: lineA.x1, y: lineA.y1 } : { x: lineA.x2, y: lineA.y2 };
  const keepB1 = Math.hypot(lineB.x1 - corner.x, lineB.y1 - corner.y) >= Math.hypot(lineB.x2 - corner.x, lineB.y2 - corner.y);
  const farB = keepB1 ? { x: lineB.x1, y: lineB.y1 } : { x: lineB.x2, y: lineB.y2 };

  const lenA = Math.hypot(farA.x - corner.x, farA.y - corner.y);
  const lenB = Math.hypot(farB.x - corner.x, farB.y - corner.y);
  if (lenA < EPS || lenB < EPS) return null;

  const uAx = (farA.x - corner.x) / lenA;
  const uAy = (farA.y - corner.y) / lenA;
  const uBx = (farB.x - corner.x) / lenB;
  const uBy = (farB.y - corner.y) / lenB;

  const updatedA = structuredClone(lineA);
  const updatedB = structuredClone(lineB);

  if (radius <= 1e-4) {
    if (keepA1) { updatedA.x2 = corner.x; updatedA.y2 = corner.y; }
    else { updatedA.x1 = corner.x; updatedA.y1 = corner.y; }
    if (keepB1) { updatedB.x2 = corner.x; updatedB.y2 = corner.y; }
    else { updatedB.x1 = corner.x; updatedB.y1 = corner.y; }
    return { updatedA, updatedB, arc: null };
  }

  const dot = Math.max(-0.999999, Math.min(0.999999, uAx * uBx + uAy * uBy));
  const halfAngle = Math.acos(dot) * 0.5;
  const tanDist = radius / Math.tan(halfAngle);
  if (!Number.isFinite(tanDist) || tanDist <= EPS || tanDist > lenA - EPS || tanDist > lenB - EPS) {
    return null;
  }

  const tA = { x: corner.x + uAx * tanDist, y: corner.y + uAy * tanDist };
  const tB = { x: corner.x + uBx * tanDist, y: corner.y + uBy * tanDist };

  const bisX = uAx + uBx;
  const bisY = uAy + uBy;
  const bisLen = Math.hypot(bisX, bisY);
  if (bisLen < EPS) return null;
  const centerDist = radius / Math.sin(halfAngle);
  const cx = corner.x + (bisX / bisLen) * centerDist;
  const cy = corner.y + (bisY / bisLen) * centerDist;

  const angA = Math.atan2(tA.y - cy, tA.x - cx);
  const angB = Math.atan2(tB.y - cy, tB.x - cx);
  let sweep = angB - angA;
  while (sweep > Math.PI) sweep -= Math.PI * 2;
  while (sweep < -Math.PI) sweep += Math.PI * 2;

  if (keepA1) { updatedA.x2 = tA.x; updatedA.y2 = tA.y; }
  else { updatedA.x1 = tA.x; updatedA.y1 = tA.y; }
  if (keepB1) { updatedB.x2 = tB.x; updatedB.y2 = tB.y; }
  else { updatedB.x1 = tB.x; updatedB.y1 = tB.y; }

  const arc: CadSceneEntityDto = {
    id: nextId(),
    kind: 'arc',
    layerId: lineA.layerId,
    name: `Fillet-R${radius.toFixed(1)}`,
    colorHex: lineA.useLayerColor ? layer.colorHex : lineA.colorHex,
    useLayerColor: lineA.useLayerColor,
    lineWeight: lineA.lineWeight,
    lineType: lineA.lineType ?? 'continuous',
    isVisible: true,
    isLocked: false,
    cx,
    cy,
    radius,
    startAngle: angA,
    sweepAngle: sweep,
  };

  return { updatedA, updatedB, arc };
}

/**
 * CHAMFER (CHA): bevels the corner between two lines by `distA` and `distB`.
 */
export function chamferTwoLines(
  lineA: CadSceneEntityDto,
  lineB: CadSceneEntityDto,
  distA: number,
  distB: number,
  layer: CadSceneLayerDto,
  nextId: () => number,
): { updatedA: CadSceneEntityDto; updatedB: CadSceneEntityDto; bevel: CadSceneEntityDto | null } | null {
  if (
    lineA.kind !== 'line' || lineB.kind !== 'line' ||
    lineA.x1 === undefined || lineA.y1 === undefined || lineA.x2 === undefined || lineA.y2 === undefined ||
    lineB.x1 === undefined || lineB.y1 === undefined || lineB.x2 === undefined || lineB.y2 === undefined
  ) {
    return null;
  }

  const corner = intersectInfiniteLines(lineA.x1, lineA.y1, lineA.x2, lineA.y2, lineB.x1, lineB.y1, lineB.x2, lineB.y2);
  if (!corner) return null;

  const keepA1 = Math.hypot(lineA.x1 - corner.x, lineA.y1 - corner.y) >= Math.hypot(lineA.x2 - corner.x, lineA.y2 - corner.y);
  const farA = keepA1 ? { x: lineA.x1, y: lineA.y1 } : { x: lineA.x2, y: lineA.y2 };
  const keepB1 = Math.hypot(lineB.x1 - corner.x, lineB.y1 - corner.y) >= Math.hypot(lineB.x2 - corner.x, lineB.y2 - corner.y);
  const farB = keepB1 ? { x: lineB.x1, y: lineB.y1 } : { x: lineB.x2, y: lineB.y2 };

  const lenA = Math.hypot(farA.x - corner.x, farA.y - corner.y);
  const lenB = Math.hypot(farB.x - corner.x, farB.y - corner.y);
  if (lenA < distA + EPS || lenB < distB + EPS) return null;

  const pA = {
    x: corner.x + ((farA.x - corner.x) / lenA) * Math.max(0, distA),
    y: corner.y + ((farA.y - corner.y) / lenA) * Math.max(0, distA),
  };
  const pB = {
    x: corner.x + ((farB.x - corner.x) / lenB) * Math.max(0, distB),
    y: corner.y + ((farB.y - corner.y) / lenB) * Math.max(0, distB),
  };

  const updatedA = structuredClone(lineA);
  const updatedB = structuredClone(lineB);
  if (keepA1) { updatedA.x2 = pA.x; updatedA.y2 = pA.y; }
  else { updatedA.x1 = pA.x; updatedA.y1 = pA.y; }
  if (keepB1) { updatedB.x2 = pB.x; updatedB.y2 = pB.y; }
  else { updatedB.x1 = pB.x; updatedB.y1 = pB.y; }

  const bevel: CadSceneEntityDto | null =
    distA > EPS || distB > EPS
      ? {
          id: nextId(),
          kind: 'line',
          layerId: lineA.layerId,
          name: `Chamfer-${distA.toFixed(1)}`,
          colorHex: lineA.useLayerColor ? layer.colorHex : lineA.colorHex,
          useLayerColor: lineA.useLayerColor,
          lineWeight: lineA.lineWeight,
          lineType: lineA.lineType ?? 'continuous',
          isVisible: true,
          isLocked: false,
          x1: pA.x,
          y1: pA.y,
          x2: pB.x,
          y2: pB.y,
        }
      : null;

  return { updatedA, updatedB, bevel };
}

/** EXPLODE (X): breaks rectangles and polylines/curves into individual editable line entities. */
export function explodeEntityToLines(entity: CadSceneEntityDto, nextId: () => number): CadSceneEntityDto[] | null {
  if (entity.kind !== 'rectangle' && entity.kind !== 'polyline' && entity.kind !== 'curve') {
    return null;
  }
  const segs = extractEntitySegments(entity);
  if (segs.length === 0) return null;

  return segs.map((s, idx) => ({
    id: nextId(),
    kind: 'line',
    layerId: entity.layerId,
    name: `${entity.name || entity.kind}-Seg${idx + 1}`,
    colorHex: entity.colorHex,
    useLayerColor: entity.useLayerColor,
    lineWeight: entity.lineWeight,
    lineType: entity.lineType ?? 'continuous',
    isVisible: entity.isVisible,
    isLocked: entity.isLocked,
    x1: s.x1,
    y1: s.y1,
    x2: s.x2,
    y2: s.y2,
  }));
}

/** JOIN (J): chains connected lines & open polylines into a single polyline (closes loop if endpoints meet). */
export function joinLinesIntoPolyline(
  entities: CadSceneEntityDto[],
  nextId: () => number,
  tolerance = 0.5,
): { consumedIds: number[]; joined: CadSceneEntityDto } | null {
  const chains: { id: number; pts: CadScenePointDto[] }[] = [];
  for (const e of entities) {
    if (e.kind === 'line' && e.x1 !== undefined && e.y1 !== undefined && e.x2 !== undefined && e.y2 !== undefined) {
      chains.push({ id: e.id, pts: [{ x: e.x1, y: e.y1 }, { x: e.x2, y: e.y2 }] });
    } else if (e.kind === 'polyline' && !e.closed && e.points && e.points.length >= 2) {
      chains.push({ id: e.id, pts: structuredClone(e.points) });
    }
  }
  if (chains.length < 2) return null;

  const used = new Set<number>([0]);
  const consumedIds = [chains[0].id];
  const merged = [...chains[0].pts];

  let progressed = true;
  while (progressed) {
    progressed = false;
    const head = merged[0];
    const tail = merged[merged.length - 1];

    for (let i = 0; i < chains.length; i++) {
      if (used.has(i)) continue;
      const pts = chains[i].pts;
      const first = pts[0];
      const last = pts[pts.length - 1];

      if (Math.hypot(tail.x - first.x, tail.y - first.y) <= tolerance) {
        merged.push(...pts.slice(1));
      } else if (Math.hypot(tail.x - last.x, tail.y - last.y) <= tolerance) {
        merged.push(...pts.slice(0, -1).reverse());
      } else if (Math.hypot(head.x - last.x, head.y - last.y) <= tolerance) {
        merged.unshift(...pts.slice(0, -1));
      } else if (Math.hypot(head.x - first.x, head.y - first.y) <= tolerance) {
        merged.unshift(...pts.slice(1).reverse());
      } else {
        continue;
      }

      used.add(i);
      consumedIds.push(chains[i].id);
      progressed = true;
      break;
    }
  }

  if (consumedIds.length < 2) return null;
  const closed = Math.hypot(merged[0].x - merged[merged.length - 1].x, merged[0].y - merged[merged.length - 1].y) <= tolerance;
  if (closed && merged.length > 3) merged.pop();

  const template = entities.find((e) => e.id === consumedIds[0])!;
  return {
    consumedIds,
    joined: {
      id: nextId(),
      kind: 'polyline',
      layerId: template.layerId,
      name: `Polyline-Joined`,
      colorHex: template.colorHex,
      useLayerColor: template.useLayerColor,
      lineWeight: template.lineWeight,
      lineType: template.lineType ?? 'continuous',
      isVisible: true,
      isLocked: false,
      points: merged,
      closed,
    },
  };
}

/** POLYGON (POL): builds a regular N-sided closed polyline from center + vertex point. */
export function createRegularPolygonEntity(
  center: CadScenePointDto,
  vertex: CadScenePointDto,
  sides: number,
  layer: CadSceneLayerDto,
  id: number,
): CadSceneEntityDto | null {
  const n = Math.max(3, Math.min(64, Math.round(sides)));
  const r = Math.hypot(vertex.x - center.x, vertex.y - center.y);
  if (r < 1e-4) return null;
  const baseAngle = Math.atan2(vertex.y - center.y, vertex.x - center.x);
  const pts: CadScenePointDto[] = [];
  for (let i = 0; i < n; i++) {
    const a = baseAngle + (i * Math.PI * 2) / n;
    pts.push({ x: center.x + Math.cos(a) * r, y: center.y + Math.sin(a) * r });
  }
  return {
    id,
    kind: 'polyline',
    layerId: layer.id,
    name: `Polygon-${n}`,
    colorHex: layer.colorHex,
    useLayerColor: true,
    lineWeight: layer.lineWeight,
    lineType: 'continuous',
    isVisible: true,
    isLocked: false,
    points: pts,
    closed: true,
  };
}

export function createRectangularArrayCopies(
  sources: CadSceneEntityDto[],
  rows: number,
  cols: number,
  spacingX: number,
  spacingY: number,
  nextId: () => number,
): CadSceneEntityDto[] {
  const rCount = Math.max(1, Math.min(50, Math.round(rows)));
  const cCount = Math.max(1, Math.min(50, Math.round(cols)));
  const created: CadSceneEntityDto[] = [];
  for (let r = 0; r < rCount; r++) {
    for (let c = 0; c < cCount; c++) {
      if (r === 0 && c === 0) continue;
      for (const src of sources) {
        const copy = translateEntityCopy(src, c * spacingX, r * spacingY);
        copy.id = nextId();
        created.push(copy);
      }
    }
  }
  return created;
}

export function createPolarArrayCopies(
  sources: CadSceneEntityDto[],
  cx: number,
  cy: number,
  count: number,
  totalAngleDeg: number,
  rotateItems: boolean,
  nextId: () => number,
): CadSceneEntityDto[] {
  const n = Math.max(2, Math.min(120, Math.round(count)));
  const fullRad = (totalAngleDeg * Math.PI) / 180;
  const step = Math.abs(totalAngleDeg) >= 359.9 ? fullRad / n : fullRad / (n - 1);
  const created: CadSceneEntityDto[] = [];

  for (let i = 1; i < n; i++) {
    const rad = step * i;
    for (const src of sources) {
      let copy: CadSceneEntityDto;
      if (rotateItems) {
        copy = rotateEntityCopy(src, cx, cy, rad);
      } else {
        // Orbit center without rotating orientation
        const ref = getRepresentativeCenter(src);
        const cos = Math.cos(rad);
        const sin = Math.sin(rad);
        const rx = cx + (ref.x - cx) * cos - (ref.y - cy) * sin;
        const ry = cy + (ref.x - cx) * sin + (ref.y - cy) * cos;
        copy = translateEntityCopy(src, rx - ref.x, ry - ref.y);
      }
      copy.id = nextId();
      created.push(copy);
    }
  }
  return created;
}

function getRepresentativeCenter(e: CadSceneEntityDto): CadScenePointDto {
  if (e.cx !== undefined && e.cy !== undefined) return { x: e.cx, y: e.cy };
  if (e.x1 !== undefined && e.y1 !== undefined && e.x2 !== undefined && e.y2 !== undefined) {
    return { x: (e.x1 + e.x2) * 0.5, y: (e.y1 + e.y2) * 0.5 };
  }
  if (e.x !== undefined && e.y !== undefined && e.width !== undefined && e.height !== undefined) {
    return { x: e.x + e.width * 0.5, y: e.y + e.height * 0.5 };
  }
  if (e.points && e.points.length > 0) {
    const sx = e.points.reduce((acc, p) => acc + p.x, 0) / e.points.length;
    const sy = e.points.reduce((acc, p) => acc + p.y, 0) / e.points.length;
    return { x: sx, y: sy };
  }
  return { x: e.x ?? 0, y: e.y ?? 0 };
}
