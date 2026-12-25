export type CadCommandCategory = 'draw' | 'modify' | 'annotate' | 'layer' | 'view' | 'settings';

export interface CadCommandSpec {
  id: string;
  name: string;
  aliases: string[];
  category: CadCommandCategory;
  zh: string;
  en: string;
  ja: string;
  usage?: string;
}

export const CAD_COMMANDS: readonly CadCommandSpec[] = [
  // Draw
  { id: 'select', name: 'SELECT', aliases: ['V', 'SEL'], category: 'draw', zh: '选择与夹点编辑', en: 'Select & Grip Edit', ja: '選択・グリップ編集' },
  { id: 'line', name: 'LINE', aliases: ['L'], category: 'draw', zh: '绘制直线段', en: 'Draw Line', ja: '線分を作図', usage: 'L -> p1 -> p2' },
  { id: 'polyline', name: 'POLYLINE', aliases: ['PL', 'P'], category: 'draw', zh: '绘制连续多段线 (C闭合)', en: 'Draw Polyline (C to close)', ja: 'ポリラインを作図' },
  { id: 'rectangle', name: 'RECTANGLE', aliases: ['REC', 'RECT', 'R'], category: 'draw', zh: '绘制矩形', en: 'Draw Rectangle', ja: '長方形を作図' },
  { id: 'circle', name: 'CIRCLE', aliases: ['C'], category: 'draw', zh: '绘制圆（圆心+半径）', en: 'Draw Circle (Center + Radius)', ja: '円を作図' },
  { id: 'arc', name: 'ARC', aliases: ['A'], category: 'draw', zh: '绘制三点圆弧', en: 'Draw 3-Point Arc', ja: '3点円弧を作図' },
  { id: 'ellipse', name: 'ELLIPSE', aliases: ['EL', 'E'], category: 'draw', zh: '绘制椭圆', en: 'Draw Ellipse', ja: '楕円を作図' },
  { id: 'polygon', name: 'POLYGON', aliases: ['POL'], category: 'draw', zh: '绘制正多边形 (默认6边)', en: 'Draw Regular Polygon', ja: '正多角形を作図', usage: 'POL -> sides -> center -> radius' },
  { id: 'spline', name: 'SPLINE', aliases: ['SPL'], category: 'draw', zh: '绘制平滑样条曲线 (Enter完成)', en: 'Draw Smooth Spline Curve', ja: 'スプライン曲線を作図' },
  { id: 'hatch', name: 'HATCH', aliases: ['H'], category: 'draw', zh: '为闭合图元添加剖面线/实体填充', en: 'Hatch / Fill Closed Shape', ja: 'ハッチング・塗りつぶし' },
  { id: 'block', name: 'BLOCK', aliases: ['B'], category: 'modify', zh: '将选中图元创建为可复用图块', en: 'Create Reusable Block', ja: 'ブロックを作成' },
  { id: 'insert', name: 'INSERT', aliases: ['IN'], category: 'draw', zh: '从图块库插入图块', en: 'Insert Block from Library', ja: 'ブロックを挿入' },

  // Modify
  { id: 'move', name: 'MOVE', aliases: ['M'], category: 'modify', zh: '移动选中图元', en: 'Move Selected Entities', ja: '移動' },
  { id: 'copy', name: 'COPY', aliases: ['CO', 'CP'], category: 'modify', zh: '复制选中图元', en: 'Copy Selected Entities', ja: '複写' },
  { id: 'rotate', name: 'ROTATE', aliases: ['RO'], category: 'modify', zh: '旋转选中图元', en: 'Rotate Selected Entities', ja: '回転', usage: 'RO -> center -> angle°' },
  { id: 'mirror', name: 'MIRROR', aliases: ['MI'], category: 'modify', zh: '镜像复制图元', en: 'Mirror Entities', ja: '鏡像' },
  { id: 'offset', name: 'OFFSET', aliases: ['O'], category: 'modify', zh: '平行偏移图元', en: 'Offset Entity', ja: 'オフセット', usage: 'O -> pick entity -> distance/side' },
  { id: 'scale', name: 'SCALE', aliases: ['SC'], category: 'modify', zh: '缩放选中图元', en: 'Scale Selected Entities', ja: '尺度変更', usage: 'SC -> base -> factor' },
  { id: 'trim', name: 'TRIM', aliases: ['TR'], category: 'modify', zh: '修剪相交线段', en: 'Trim Segment at Intersections', ja: 'トリム' },
  { id: 'extend', name: 'EXTEND', aliases: ['EX'], category: 'modify', zh: '延伸直线至最近边界', en: 'Extend Line to Nearest Boundary', ja: '延長' },
  { id: 'fillet', name: 'FILLET', aliases: ['F'], category: 'modify', zh: '两直线倒圆角 (输入R设置半径)', en: 'Fillet Two Lines (type R for radius)', ja: 'フィレット', usage: 'F -> line1 -> line2 (or R 15)' },
  { id: 'chamfer', name: 'CHAMFER', aliases: ['CHA'], category: 'modify', zh: '两直线倒斜角 (输入D设置距离)', en: 'Chamfer Two Lines (type D for dist)', ja: '面取り', usage: 'CHA -> line1 -> line2 (or D 10)' },
  { id: 'array', name: 'ARRAY', aliases: ['AR'], category: 'modify', zh: '矩形 / 环形阵列复制', en: 'Rectangular / Polar Array', ja: '配列複写' },
  { id: 'explode', name: 'EXPLODE', aliases: ['X'], category: 'modify', zh: '分解矩形/多段线为独立线段', en: 'Explode Rect/Polyline to Lines', ja: '分解' },
  { id: 'join', name: 'JOIN', aliases: ['J'], category: 'modify', zh: '合并相连线段为多段线', en: 'Join Connected Lines into Polyline', ja: '結合' },
  { id: 'matchprop', name: 'MATCHPROP', aliases: ['MA'], category: 'modify', zh: '特性匹配（格式刷）', en: 'Match Properties (Format Painter)', ja: 'プロパティコピー' },
  { id: 'delete', name: 'ERASE', aliases: ['DEL', 'DELETE'], category: 'modify', zh: '删除选中图元', en: 'Erase Selected Entities', ja: '削除' },
  { id: 'undo', name: 'UNDO', aliases: ['U'], category: 'modify', zh: '撤销上一步操作', en: 'Undo Last Operation', ja: '元に戻す' },
  { id: 'redo', name: 'REDO', aliases: ['REDO'], category: 'modify', zh: '重做操作', en: 'Redo Operation', ja: 'やり直し' },

  // Annotate
  { id: 'text', name: 'TEXT', aliases: ['T', 'DT'], category: 'annotate', zh: '放置文字标注', en: 'Place Text Annotation', ja: '文字を配置' },
  { id: 'dimension', name: 'DIM', aliases: ['D', 'DLI', 'DAL'], category: 'annotate', zh: '对齐尺寸标注', en: 'Aligned Dimension', ja: '寸法記入' },
  { id: 'dimradius', name: 'DIMRADIUS', aliases: ['DRA'], category: 'annotate', zh: '半径标注（点击圆或圆弧）', en: 'Radius Dimension (click circle/arc)', ja: '半径寸法' },
  { id: 'dimdiameter', name: 'DIMDIAMETER', aliases: ['DDI'], category: 'annotate', zh: '直径标注（点击圆或圆弧）', en: 'Diameter Dimension (click circle/arc)', ja: '直径寸法' },
  { id: 'dimangular', name: 'DIMANGULAR', aliases: ['DAN'], category: 'annotate', zh: '三点角度标注（顶点+两条边点）', en: 'Angular Dimension (vertex + 2 rays)', ja: '角度寸法' },
  { id: 'measure', name: 'DIST', aliases: ['DI', 'I', 'MEASURE'], category: 'annotate', zh: '测量距离与角度', en: 'Measure Distance & Angle', ja: '距離計測' },
  { id: 'area', name: 'AREA', aliases: ['AA'], category: 'annotate', zh: '多点围合面积与周长测量', en: 'Measure Polygon Area & Perimeter', ja: '面積・周長計測' },
  { id: 'comment', name: 'COMMENT', aliases: ['CM'], category: 'annotate', zh: '放置云端审图批注钉点', en: 'Place Pinned Review Comment', ja: 'レビューコメントを配置' },
  { id: 'ai', name: 'AI', aliases: ['COPILOT'], category: 'annotate', zh: '打开 AI 智能绘图与审图助手', en: 'Open AI CAD Copilot Panel', ja: 'AI CAD コパイロットを開く' },

  // Layer
  { id: 'layer', name: 'LAYER', aliases: ['LA'], category: 'layer', zh: '打开完整图层特性管理器', en: 'Open Layer Properties Manager', ja: '画層プロパティ管理を開く' },
  { id: 'layiso', name: 'LAYISO', aliases: ['LI'], category: 'layer', zh: '隔离选中图元/当前图层', en: 'Isolate Selected or Current Layer', ja: '選択画層を分離' },
  { id: 'layuniso', name: 'LAYUNISO', aliases: ['LU'], category: 'layer', zh: '取消图层隔离并恢复可见性', en: 'Unisolate & Restore Layers', ja: '画層分離を解除' },

  // View & Settings
  { id: 'fit', name: 'ZOOM', aliases: ['Z', 'ZE', 'FIT'], category: 'view', zh: '缩放至全图范围', en: 'Zoom to Extents', ja: '全体表示' },
  { id: 'selectall', name: 'SELECTALL', aliases: ['ALL'], category: 'view', zh: '全选可见未锁定图元', en: 'Select All Visible Entities', ja: 'すべて選択' },
  { id: 'dyn', name: 'DYNMODE', aliases: ['DYN'], category: 'settings', zh: '开关动态输入 (F12)', en: 'Toggle Dynamic Input (F12)', ja: 'ダイナミック入力切替 (F12)' },
  { id: 'polar', name: 'POLAR', aliases: ['F10'], category: 'settings', zh: '开关极轴追踪 15°/30°/45° (F10)', en: 'Toggle Polar Tracking (F10)', ja: '極トラッキング切替 (F10)' },
  { id: 'ortho', name: 'ORTHO', aliases: ['F8'], category: 'settings', zh: '开关正交模式 (F8)', en: 'Toggle Ortho Mode (F8)', ja: '直交モード切替 (F8)' },
  { id: 'snap', name: 'OSNAP', aliases: ['OS', 'SNAP'], category: 'settings', zh: '开关对象捕捉 (F3)', en: 'Toggle Object Snap (F3)', ja: 'オブジェクトスナップ切替 (F3)' },
  { id: 'grid', name: 'GRID', aliases: ['GR'], category: 'settings', zh: '开关背景网格 (F7)', en: 'Toggle Grid (F7)', ja: 'グリッド表示切替 (F7)' },
];

export function searchCadCommands(rawQuery: string, maxResults = 8): CadCommandSpec[] {
  const q = rawQuery.trim().toUpperCase();
  if (!q) return [];
  // Do not autocomplete numeric coordinate entries like "100,50" or "@50<45"
  if (/^[-+@0-9.]/.test(q)) return [];

  const exact: CadCommandSpec[] = [];
  const prefix: CadCommandSpec[] = [];
  const contains: CadCommandSpec[] = [];

  for (const cmd of CAD_COMMANDS) {
    if (cmd.name === q || cmd.aliases.includes(q)) {
      exact.push(cmd);
    } else if (cmd.name.startsWith(q) || cmd.aliases.some((a) => a.startsWith(q))) {
      prefix.push(cmd);
    } else if (cmd.name.includes(q) || cmd.zh.includes(rawQuery.trim()) || cmd.en.toUpperCase().includes(q)) {
      contains.push(cmd);
    }
  }

  return [...exact, ...prefix, ...contains].slice(0, maxResults);
}
