// Visualizador de replays do daRosa Tráfego.
// Lê o que o programa publicou em ../p/<slug>/ (projeto.json, cena-N.json, replay-N.bin e a foto) e reproduz a
// simulação num canvas: a rede já vem com a geometria calculada, aqui só se pinta. O formato do replay está
// descrito em src/Trafego.Core/Web/ReplayFile.cs.

const $ = id => document.getElementById(id);
const canvas = $('mapa');
const ctx = canvas.getContext('2d');
const slug = new URLSearchParams(location.search).get('p');
const base = `../p/${encodeURIComponent(slug ?? '')}/`;

const TAU = Math.PI * 2;
const view = { zoom: 1, panX: 0, panY: 0 };      // tela (px) = mundo (m) × zoom + pan
const loaded = new Map();                        // índice do cenário → { scene, replay }
let manifest = null, scene = null, replay = null, background = null;
let results = [];                                // por cenário: os resultados (null enquanto carregam ou se não há)
let current = 0;                                 // índice do cenário na tela
let selected = null;                             // objeto clicado no mapa: { type, … }
const shown = { vehicles: [], hulls: [] };       // o que o último quadro desenhou, para achar o que foi clicado
let time = 0, playing = false, speed = 10, dirty = true, scrubbing = false;

// ---------------------------------------------------------------- replay

async function loadReplay(url) {
  const res = await fetch(url);
  if (!res.ok) throw new Error(`replay não encontrado (${res.status})`);
  if (!('DecompressionStream' in window)) throw new Error('este navegador é antigo demais para abrir o replay');
  const buf = await new Response(res.body.pipeThrough(new DecompressionStream('gzip'))).arrayBuffer();
  const d = new DataView(buf);
  if (d.getUint32(0, true) !== 0x52465254) throw new Error('arquivo de replay inválido');
  const version = d.getUint16(4, true);
  if (version < 1 || version > 2) throw new Error('replay de uma versão mais nova: atualize a página');
  const begin = d.getFloat64(8, true), dt = d.getFloat32(16, true);
  const frames = d.getUint32(20, true), n = d.getUint32(24, true);
  const nSignals = d.getUint16(28, true), nHulls = d.getUint16(30, true);
  let o = 32;

  const start = new Int32Array(n), count = new Int32Array(n), offset = new Int32Array(n);
  const length = new Float32Array(n), width = new Float32Array(n), truck = new Uint8Array(n);
  let total = 0;
  for (let i = 0; i < n; i++, o += 16) {
    start[i] = d.getUint32(o, true);
    count[i] = d.getUint32(o + 4, true);
    length[i] = d.getUint16(o + 8, true) / 100;
    width[i] = d.getUint16(o + 10, true) / 100;
    truck[i] = d.getUint8(o + 12) & 1;
    offset[i] = total;
    total += count[i];
  }
  // Cada veículo: x e y como diferenças de um quadro para o seguinte (cm), depois a direção.
  const X = new Float32Array(total), Y = new Float32Array(total), H = new Float32Array(total);
  for (let i = 0; i < n; i++) {
    const c = count[i], b = offset[i];
    let acc = 0;
    for (let k = 0; k < c; k++, o += 4) { acc += d.getInt32(o, true); X[b + k] = acc / 100; }
    acc = 0;
    for (let k = 0; k < c; k++, o += 4) { acc += d.getInt32(o, true); Y[b + k] = acc / 100; }
    for (let k = 0; k < c; k++, o += 2) H[b + k] = d.getUint16(o, true) / 65536 * TAU;
  }
  const signals = [];
  for (let i = 0; i < nSignals; i++, o += frames) signals.push(new Uint8Array(buf, o, frames));
  const hulls = [];
  for (let i = 0; i < nHulls; i++) {
    const link = new Int32Array(frames), from = new Float32Array(frames), to = new Float32Array(frames);
    for (let k = 0; k < frames; k++, o += 4) link[k] = d.getInt32(o, true);
    for (let k = 0; k < frames; k++, o += 2) from[k] = d.getUint16(o, true) / 65535;
    for (let k = 0; k < frames; k++, o += 2) to[k] = d.getUint16(o, true) / 65535;
    const aboard = new Uint16Array(frames);        // da versão 2 em diante
    if (version >= 2) for (let k = 0; k < frames; k++, o += 2) aboard[k] = d.getUint16(o, true);
    hulls.push({ link, from, to, aboard, counted: version >= 2 });
  }
  return { begin, dt, frames, end: begin + Math.max(0, frames - 1) * dt, n, start, count, offset, length, width, truck, X, Y, H, signals, hulls };
}

// ---------------------------------------------------------------- geometria (linhas como [x0, y0, x1, y1, …])

function polyline(flat) {
  const n = flat.length >> 1, cum = new Float64Array(n);
  for (let i = 1; i < n; i++) cum[i] = cum[i - 1] + Math.hypot(flat[2 * i] - flat[2 * i - 2], flat[2 * i + 1] - flat[2 * i - 1]);
  return { p: flat, n, cum, len: n ? cum[n - 1] : 0 };
}

/** Ponto e tangente a s metros do começo: [x, y, tx, ty]. */
function pointAt(pl, s) {
  s = Math.min(Math.max(s, 0), pl.len);
  let i = 1;
  while (i < pl.n - 1 && pl.cum[i] < s) i++;
  const ax = pl.p[2 * i - 2], ay = pl.p[2 * i - 1], bx = pl.p[2 * i], by = pl.p[2 * i + 1];
  const seg = pl.cum[i] - pl.cum[i - 1] || 1, t = (s - pl.cum[i - 1]) / seg;
  return [ax + (bx - ax) * t, ay + (by - ay) * t, (bx - ax) / seg, (by - ay) / seg];
}

function slice(pl, s0, s1) {
  const a = pointAt(pl, s0), b = pointAt(pl, s1), out = [a[0], a[1]];
  for (let i = 1; i < pl.n - 1; i++)
    if (pl.cum[i] > s0 + 1e-6 && pl.cum[i] < s1 - 1e-6) out.push(pl.p[2 * i], pl.p[2 * i + 1]);
  out.push(b[0], b[1]);
  return out;
}

/** Linha paralela, d metros à esquerda (negativo = direita). A esquerda da tangente (tx, ty) é (ty, -tx). */
function offsetLine(flat, d) {
  const n = flat.length >> 1, out = new Array(flat.length);
  for (let i = 0; i < n; i++) {
    let nx = 0, ny = 0;
    if (i > 0) { const dx = flat[2 * i] - flat[2 * i - 2], dy = flat[2 * i + 1] - flat[2 * i - 1], l = Math.hypot(dx, dy) || 1; nx += dy / l; ny -= dx / l; }
    if (i < n - 1) { const dx = flat[2 * i + 2] - flat[2 * i], dy = flat[2 * i + 3] - flat[2 * i + 1], l = Math.hypot(dx, dy) || 1; nx += dy / l; ny -= dx / l; }
    const l = Math.hypot(nx, ny) || 1;
    // Nos vértices, o canto fica mais longe que d (limitado, para curvas fechadas não espetarem).
    const miter = i > 0 && i < n - 1 ? Math.min(4, 2 / l) : 1;
    out[2 * i] = flat[2 * i] + nx / l * d * miter;
    out[2 * i + 1] = flat[2 * i + 1] + ny / l * d * miter;
  }
  return out;
}

function trace(path, flat, close) {
  path.moveTo(flat[0], flat[1]);
  for (let i = 2; i < flat.length; i += 2) path.lineTo(flat[i], flat[i + 1]);
  if (close) path.closePath();
}

function ribbon(flat, right, left) {
  const l = offsetLine(flat, left), r = offsetLine(flat, right), path = new Path2D();
  trace(path, l, false);
  for (let i = r.length - 2; i >= 0; i -= 2) path.lineTo(r[i], r[i + 1]);
  path.closePath();
  return path;
}

// ---------------------------------------------------------------- cena

function prepareScene(s) {
  const road = r => {
    const outline = new Path2D(), dividers = new Path2D();
    trace(outline, r.outline, true);
    for (const dv of r.dividers ?? []) trace(dividers, dv, false);
    const widths = r.widths ?? [];
    return { ...r, outlinePath: outline, dividerPath: dividers, axisLine: polyline(r.axis), centers: r.centers ?? [], widths, total: widths.reduce((a, b) => a + b, 0) };
  };
  const links = (s.links ?? []).map(road), connectors = (s.connectors ?? []).map(road);
  const slots = [];                              // casco do replay → balsa
  for (const f of s.ferries ?? [])
    for (let v = 0; v < (f.vessels ?? 1); v++) slots.push(f);
  const measurements = (s.measurements ?? []).map(m => {
    let area = null;
    if (m.area) { area = new Path2D(); trace(area, m.area, true); }
    return { ...m, id: m.id ?? 0, areaPath: area };
  });
  return { ...s, links, connectors, measurements, signals: s.signals ?? [], linkById: new Map(links.map(l => [l.id ?? 0, l])), slots, arrows: null, arrowKey: null };
}

/** Setas de sentido no centro de cada faixa, a uns 120 px uma da outra; refeitas só quando o zoom muda bastante. */
function arrowsFor(s) {
  const key = Math.round(Math.log2(view.zoom) * 3);
  if (s.arrowKey === key) return s.arrows;
  const zoom = 2 ** (key / 3), spacing = Math.max(120 / zoom, 5), path = new Path2D();
  for (const r of [...s.links, ...s.connectors]) {
    const len = r.axisLine.len;
    if (len <= 0) continue;
    const count = Math.max(1, Math.floor(len / spacing));
    for (let k = 0; k < count; k++) {
      const [x, y, tx, ty] = pointAt(r.axisLine, len * (k + 0.5) / count), nx = ty, ny = -tx;
      for (let i = 0; i < r.centers.length; i++) {
        const size = Math.min(r.widths[i] * 0.3, 10 / zoom);
        const tipX = x + nx * r.centers[i] + tx * size, tipY = y + ny * r.centers[i] + ty * size;
        const backX = tipX - tx * 2 * size, backY = tipY - ty * 2 * size;
        path.moveTo(tipX, tipY);
        path.lineTo(backX + nx * size, backY + ny * size);
        path.lineTo(backX - nx * size, backY - ny * size);
        path.closePath();
      }
    }
  }
  s.arrowKey = key;
  return s.arrows = path;
}

// ---------------------------------------------------------------- desenho

const EDGE = 'rgba(235,238,242,.86)';
const SIGNAL = ['#e74c3c', '#f1c40f', '#2ecc71'];
const SIGNAL_NAME = ['vermelho', 'amarelo', 'verde'];
const MEASURE = { count: '#00bbf9', queue: '#ff5d73', travelTime: '#9be564' };
const ACCENT = '#4cc2ff';

/** Cor pela velocidade: vermelho parado → amarelo → verde a 60 km/h ou mais; caminhão mais escuro. */
const SPEED_COLORS = Array.from({ length: 32 }, (_, i) => {
  const t = (i % 16) / 15, k = i < 16 ? 1 : 0.75;
  const r = t < 0.5 ? 1 : 2 - 2 * t, g = t < 0.5 ? 2 * t : 1;
  return `rgb(${Math.round(230 * r * k)},${Math.round(210 * g * k)},${Math.round(60 * k)})`;
});

function resize() {
  const dpr = window.devicePixelRatio || 1, w = Math.round(canvas.clientWidth * dpr), h = Math.round(canvas.clientHeight * dpr);
  if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
  return dpr;
}

function draw() {
  const dpr = resize(), z = view.zoom, px = 1 / z;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.fillStyle = '#15181d';
  ctx.fillRect(0, 0, canvas.clientWidth, canvas.clientHeight);
  if (!scene) return;
  ctx.setTransform(dpr * z, 0, 0, dpr * z, dpr * view.panX, dpr * view.panY);
  ctx.lineJoin = 'round';

  if (background?.image)
    ctx.drawImage(background.image, background.x, background.y, background.image.naturalWidth * background.mpp, background.image.naturalHeight * background.mpp);

  for (const l of scene.links) {
    ctx.fillStyle = l.water ? 'rgba(40,110,190,.47)' : 'rgba(62,70,82,.69)';
    ctx.fill(l.outlinePath);
    ctx.strokeStyle = l.water ? 'rgba(120,190,255,.86)' : EDGE;
    ctx.lineWidth = (l.water ? 1.5 : 1) * px;
    ctx.setLineDash(l.water ? [4 * px, 4 * px] : []);
    ctx.stroke(l.outlinePath);
    ctx.strokeStyle = EDGE;
    ctx.lineWidth = px;
    ctx.setLineDash([6 * px, 6 * px]);
    ctx.stroke(l.dividerPath);
  }
  for (const c of scene.connectors) {
    ctx.fillStyle = 'rgba(104,78,148,.69)';
    ctx.fill(c.outlinePath);
    ctx.strokeStyle = EDGE;
    ctx.lineWidth = 0.8 * px;
    ctx.setLineDash([]);
    ctx.stroke(c.outlinePath);
    ctx.lineWidth = px;
    ctx.setLineDash([3 * px, 5 * px]);
    ctx.stroke(c.dividerPath);
  }
  ctx.setLineDash([]);
  ctx.fillStyle = 'rgba(235,238,242,.78)';
  ctx.fill(arrowsFor(scene));

  if (selected?.type === 'link' || selected?.type === 'connector') {
    ctx.strokeStyle = ACCENT;
    ctx.lineWidth = 3 * px;
    ctx.stroke(selected.road.outlinePath);
  }
  drawMeasurements(px);

  let present = 0, stopped = 0;
  shown.vehicles.length = shown.hulls.length = 0;
  if (replay) {
    const f = Math.min(Math.max((time - replay.begin) / replay.dt, 0), Math.max(0, replay.frames - 1));
    const i0 = Math.floor(f), a = f - i0;
    shown.frame = i0;
    drawHulls(i0, a, px);
    [present, stopped] = drawVehicles(i0, a, px);
    drawSignals(i0, px);
  }
  drawScale(dpr);
  showSelection();
  $('hora').textContent = clock(time);
  $('resumo').textContent = `${present} veículo${present === 1 ? '' : 's'} na rede · ${stopped} parado${stopped === 1 ? '' : 's'}`;
}

function drawHulls(i0, a, px) {
  for (let s = 0; s < replay.hulls.length; s++) {
    const h = replay.hulls[s], ferry = scene.slots[s], link = scene.linkById.get(h.link[i0]);
    if (!ferry || !link || h.link[i0] < 0) continue;
    let from = h.from[i0], to = h.to[i0];
    if (i0 + 1 < replay.frames && h.link[i0 + 1] === h.link[i0]) {
      from += (h.from[i0 + 1] - from) * a;
      to += (h.to[i0 + 1] - to) * a;
    }
    const s0 = from * link.axisLine.len, s1 = to * link.axisLine.len;
    if (s1 - s0 < 0.5) continue;
    const lanes = ferry.lanes ?? 1, laneWidth = ferry.laneWidth ?? 3.2, deck = lanes * laneWidth;
    const half = Math.max(link.total, deck) / 2 + 1.5;
    ctx.fillStyle = 'rgba(236,240,244,.92)';
    ctx.strokeStyle = '#cc3467';
    ctx.lineWidth = 2 * px;
    const hull = ribbon(slice(link.axisLine, s0, s1), -half, half);
    ctx.fill(hull);
    if (selected?.type === 'hull' && selected.slot === s) {
      ctx.strokeStyle = ACCENT;
      ctx.lineWidth = 3.5 * px;
    }
    ctx.stroke(hull);
    shown.hulls.push({ slot: s, path: hull, ferry, aboard: h.counted ? h.aboard[i0] : null, moving: Math.abs(h.from[Math.min(i0 + 1, replay.frames - 1)] - h.from[i0]) > 1e-6 });
    if (lanes < 2) continue;
    const inner = slice(link.axisLine, s0 + 1, Math.max(s0 + 1.5, s1 - 1)), lines = new Path2D();
    for (let k = 1; k < lanes; k++) trace(lines, offsetLine(inner, -deck / 2 + k * laneWidth), false);
    ctx.strokeStyle = 'rgba(120,130,140,.55)';
    ctx.lineWidth = px;
    ctx.setLineDash([4 * px, 3 * px]);
    ctx.stroke(lines);
    ctx.setLineDash([]);
  }
}

function drawVehicles(i0, a, px) {
  const r = replay, buckets = new Array(32);
  let present = 0, stopped = 0;
  for (let v = 0; v < r.n; v++) {
    const k = i0 - r.start[v];
    if (k < 0) break;                            // os veículos estão na ordem em que entraram
    if (k >= r.count[v]) continue;
    const o = r.offset[v] + k;
    let x = r.X[o], y = r.Y[o], h = r.H[o], moved;
    if (k + 1 < r.count[v]) {
      const dx = r.X[o + 1] - x, dy = r.Y[o + 1] - y;
      let dh = r.H[o + 1] - h;
      if (dh > Math.PI) dh -= TAU; else if (dh < -Math.PI) dh += TAU;
      moved = Math.hypot(dx, dy);
      x += dx * a; y += dy * a; h += dh * a;
    } else moved = k > 0 ? Math.hypot(x - r.X[o - 1], y - r.Y[o - 1]) : 0;
    const speed = moved / r.dt;
    present++;
    if (speed < 0.1) stopped++;

    shown.vehicles.push(v, x, y, h, speed);
    const b = Math.round(Math.min(speed / (60 / 3.6), 1) * 15) + (r.truck[v] ? 16 : 0);
    const path = buckets[b] ??= new Path2D();
    const fx = Math.cos(h) * r.length[v] / 2, fy = Math.sin(h) * r.length[v] / 2;
    const nx = -Math.sin(h) * r.width[v] / 2, ny = Math.cos(h) * r.width[v] / 2;
    path.moveTo(x + fx + nx, y + fy + ny);
    path.lineTo(x + fx - nx, y + fy - ny);
    path.lineTo(x - fx - nx, y - fy - ny);
    path.lineTo(x - fx + nx, y - fy + ny);
    path.closePath();
  }
  ctx.strokeStyle = 'rgba(0,0,0,.78)';
  ctx.lineWidth = px;
  for (let b = 0; b < 32; b++) {
    if (!buckets[b]) continue;
    ctx.fillStyle = SPEED_COLORS[b];
    ctx.fill(buckets[b]);
    ctx.stroke(buckets[b]);
  }
  if (selected?.type === 'vehicle') {              // o veículo escolhido: um anel em volta
    const i = indexOfShown(selected.v);
    if (i >= 0) {
      ctx.strokeStyle = ACCENT;
      ctx.lineWidth = 2.5 * px;
      ctx.beginPath();
      ctx.arc(shown.vehicles[i + 1], shown.vehicles[i + 2], r.length[selected.v] / 2 + 1.2 + 3 * px, 0, TAU);
      ctx.stroke();
    }
  }
  return [present, stopped];
}

function indexOfShown(v) {
  for (let i = 0; i < shown.vehicles.length; i += 5) if (shown.vehicles[i] === v) return i;
  return -1;
}

/** Medições: a área em que a fila é medida e as barras que atravessam a pista (azul contagem, vermelho fila, verde tempo de viagem). */
function drawMeasurements(px) {
  ctx.lineCap = 'butt';
  for (const m of scene.measurements) {
    const on = selected?.type === 'measurement' && selected.m === m;
    if (m.areaPath) {
      ctx.fillStyle = on ? 'rgba(255,93,115,.42)' : 'rgba(255,93,115,.24)';
      ctx.fill(m.areaPath);
    }
    for (const [color, w] of [[on ? ACCENT : '#000', Math.max(1.4, (on ? 8 : 6) * px)], [MEASURE[m.kind] ?? MEASURE.travelTime, Math.max(0.9, 3.5 * px)]]) {
      ctx.strokeStyle = color;
      ctx.lineWidth = w;
      ctx.beginPath();
      for (const b of m.bars ?? []) { ctx.moveTo(b[0], b[1]); ctx.lineTo(b[2], b[3]); }
      ctx.stroke();
    }
  }
}

/** Cabeças semafóricas: uma barra atravessando o começo do conector, na cor do grupo naquele instante. */
function drawSignals(i0, px) {
  ctx.lineCap = 'butt';
  for (let i = 0; i < scene.signals.length; i++) {
    const s = scene.signals[i], state = replay.signals[i]?.[i0] ?? 0;
    for (const [color, w] of [['#000', Math.max(1.2, 6 * px)], [SIGNAL[state] ?? SIGNAL[0], Math.max(0.8, 4 * px)]]) {
      ctx.strokeStyle = color;
      ctx.lineWidth = w;
      ctx.beginPath();
      ctx.moveTo(s.a[0], s.a[1]);
      ctx.lineTo(s.b[0], s.b[1]);
      ctx.stroke();
    }
  }
}

/** Escala no canto inferior esquerdo: um comprimento redondo que dê uns 100 px. */
function drawScale(dpr) {
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  const target = 110 / view.zoom, pow = 10 ** Math.floor(Math.log10(target));
  const meters = [5, 2, 1].map(m => m * pow).find(m => m <= target) ?? pow, w = meters * view.zoom;
  const x = 14, y = canvas.clientHeight - 16;
  ctx.strokeStyle = '#fff';
  ctx.lineWidth = 1.5;
  ctx.beginPath();
  ctx.moveTo(x, y - 5); ctx.lineTo(x, y); ctx.lineTo(x + w, y); ctx.lineTo(x + w, y - 5);
  ctx.stroke();
  ctx.fillStyle = '#fff';
  ctx.font = '13px Barlow, system-ui, sans-serif';
  ctx.textAlign = 'center';
  ctx.fillText(meters >= 1000 ? `${meters / 1000} km` : `${meters} m`, x + w / 2, y - 8);
}

function clock(t) {
  const s = Math.max(0, Math.floor(t)) % 86400, two = n => String(n).padStart(2, '0');
  return `${two(Math.floor(s / 3600))}:${two(Math.floor(s % 3600 / 60))}:${two(s % 60)}`;
}

// ---------------------------------------------------------------- vista

function zoomAt(x, y, factor) {
  const z = Math.min(Math.max(view.zoom * factor, 0.02), 80);
  factor = z / view.zoom;
  view.panX = x - (x - view.panX) * factor;
  view.panY = y - (y - view.panY) * factor;
  view.zoom = z;
  dirty = true;
}

function fit() {
  if (!scene) return;
  const [minX, minY, maxX, maxY] = scene.bounds, w = canvas.clientWidth, h = canvas.clientHeight;
  const margin = Math.min(48, w * 0.08);
  view.zoom = Math.min((w - 2 * margin) / Math.max(maxX - minX, 20), (h - 2 * margin) / Math.max(maxY - minY, 20));
  view.panX = w / 2 - (minX + maxX) / 2 * view.zoom;
  view.panY = h / 2 - (minY + maxY) / 2 * view.zoom;
  dirty = true;
}

const pointers = new Map();
canvas.addEventListener('pointerdown', e => {
  canvas.setPointerCapture(e.pointerId);
  pointers.set(e.pointerId, { x: e.offsetX, y: e.offsetY });
  canvas.classList.add('arrastando');
});
canvas.addEventListener('pointermove', e => {
  const p = pointers.get(e.pointerId);
  if (!p) return;
  if (pointers.size === 1) {
    view.panX += e.offsetX - p.x;
    view.panY += e.offsetY - p.y;
  } else if (pointers.size === 2) {              // dois dedos: aproxima em torno do meio e arrasta junto
    const other = [...pointers.entries()].find(([id]) => id !== e.pointerId)[1];
    const before = Math.hypot(p.x - other.x, p.y - other.y), after = Math.hypot(e.offsetX - other.x, e.offsetY - other.y);
    const mx = (e.offsetX + other.x) / 2, my = (e.offsetY + other.y) / 2;
    view.panX += (e.offsetX - p.x) / 2;
    view.panY += (e.offsetY - p.y) / 2;
    if (before > 0) zoomAt(mx, my, after / before);
  }
  p.x = e.offsetX;
  p.y = e.offsetY;
  dirty = true;
});
let press = null;                                 // onde o toque começou: sem arrastar, é um clique num objeto
canvas.addEventListener('pointerdown', e => { press = pointers.size === 1 ? { x: e.offsetX, y: e.offsetY } : null; });
canvas.addEventListener('pointerup', e => {
  if (press && Math.hypot(e.offsetX - press.x, e.offsetY - press.y) < 5) select(pick(e.offsetX, e.offsetY));
  press = null;
});
for (const type of ['pointerup', 'pointercancel'])
  canvas.addEventListener(type, e => {
    pointers.delete(e.pointerId);
    if (pointers.size === 0) canvas.classList.remove('arrastando');
  });
canvas.addEventListener('wheel', e => {
  e.preventDefault();
  zoomAt(e.offsetX, e.offsetY, Math.exp(-e.deltaY * (e.deltaMode === 1 ? 0.05 : 0.0015)));
}, { passive: false });

$('mais').onclick = () => zoomAt(canvas.clientWidth / 2, canvas.clientHeight / 2, 1.5);
$('menos').onclick = () => zoomAt(canvas.clientWidth / 2, canvas.clientHeight / 2, 1 / 1.5);
$('enquadrar').onclick = fit;
// O mapa mudou de tamanho (janela, painel de resultados): o que estava no centro continua no centro.
let stage = { w: canvas.clientWidth, h: canvas.clientHeight };
new ResizeObserver(() => {
  const w = canvas.clientWidth, h = canvas.clientHeight;
  if (scene && stage.w > 0 && w > 0) {
    view.panX += (w - stage.w) / 2;
    view.panY += (h - stage.h) / 2;
  }
  stage = { w, h };
  dirty = true;
  layoutScenarios();
}).observe(canvas);

// ---------------------------------------------------------------- tempo

function setPlaying(on) {
  playing = on && !!replay;
  if (playing && time >= replay.end - 1e-6) time = replay.begin;   // no fim, tocar recomeça
  $('tocar').textContent = playing ? '❚❚' : '▶';
  $('tocar').setAttribute('aria-label', playing ? 'Pausar' : 'Tocar');
  dirty = true;
}

function seek(t) {
  if (!replay) return;
  time = Math.min(Math.max(t, replay.begin), replay.end);
  dirty = true;
}

$('tocar').onclick = () => setPlaying(!playing);
$('velocidade').onchange = e => { speed = Number(e.target.value); };
const line = $('linha');
line.addEventListener('input', () => {
  scrubbing = true;
  if (replay) seek(replay.begin + line.value / 1000 * (replay.end - replay.begin));
});
line.addEventListener('change', () => { scrubbing = false; });

addEventListener('keydown', e => {
  if (e.target instanceof HTMLSelectElement || e.target instanceof HTMLButtonElement && e.key === ' ') return;
  if (e.key === ' ') { e.preventDefault(); setPlaying(!playing); }
  else if (e.key === 'ArrowRight') seek(time + 30);
  else if (e.key === 'ArrowLeft') seek(time - 30);
  else if (e.key === 'f' || e.key === 'F') fit();
});

let last = performance.now();
function tick(now) {
  const elapsed = Math.min(0.1, (now - last) / 1000);
  last = now;
  if (playing && replay) {
    time += elapsed * speed;
    if (time >= replay.end) { time = replay.end; setPlaying(false); }
    dirty = true;
  }
  if (dirty) {
    dirty = false;
    draw();
    if (replay && !scrubbing) line.value = Math.round((time - replay.begin) / Math.max(1e-9, replay.end - replay.begin) * 1000);
  }
  requestAnimationFrame(tick);
}

// ---------------------------------------------------------------- carga

function fail(message) {
  const box = $('aviso');
  box.hidden = false;
  box.textContent = message + ' ';
  const back = document.createElement('a');
  back.href = '../';
  back.textContent = 'Ver todos os projetos';
  box.append(back);
}

/**
 * Cenários como abas sobre o mapa quando cabem entre o relógio e os botões de zoom; senão, a lista da barra do topo.
 * As duas formas mostram sempre o mesmo cenário.
 */
function layoutScenarios() {
  if (!manifest || manifest.scenarios.length < 2) return;
  const tabs = $('abas'), stage = canvas.clientWidth;
  tabs.hidden = false;
  tabs.classList.add('medindo');
  // Centralizadas: o que sobra de cada lado tem de livrar o maior dos dois cantos (relógio à esquerda, zoom à direita).
  const side = Math.max($('info').hidden ? 0 : $('info').offsetWidth, $('ajuste').hidden ? 0 : $('ajuste').offsetWidth) + 24;
  const fits = tabs.offsetWidth + 2 * side <= stage;
  tabs.classList.remove('medindo');
  tabs.hidden = !fits;
  $('cenario').hidden = fits;
}

function markScenario(index) {
  $('cenario').value = index;
  [...$('abas').children].forEach((b, i) => b.setAttribute('aria-pressed', i === index));
}

async function showScenario(index) {
  const files = manifest.scenarios[index];
  markScenario(index);
  $('aviso').hidden = false;
  $('aviso').textContent = `Carregando ${manifest.scenarios.length > 1 ? `o cenário “${files.name}”` : 'a simulação'}…`;
  let entry = loaded.get(index);
  if (!entry) {
    loadResults(index);
    const [sceneJson, rep] = await Promise.all([
      fetch(base + files.scene).then(r => { if (!r.ok) throw new Error('cena não encontrada'); return r.json(); }),
      loadReplay(base + files.replay),
    ]);
    entry = { scene: prepareScene(sceneJson), replay: rep };
    loaded.set(index, entry);
  }
  const first = !scene;
  ({ scene, replay } = entry);
  current = index;
  select(null);
  $('intervalo').textContent = `${clock(replay.begin).slice(0, 5)} – ${clock(replay.end).slice(0, 5)}`;
  $('aviso').hidden = true;
  for (const id of ['info', 'ajuste', 'tempo']) $(id).hidden = false;
  layoutScenarios();
  if (first && !$('resultados').hidden) showHint();
  if (first) {
    time = replay.begin;
    fit();
    setPlaying(true);
  } else seek(time);                             // trocar de cenário mantém o instante e a vista
}

// ---------------------------------------------------------------- objeto escolhido

function distanceToSegment(x, y, ax, ay, bx, by) {
  const dx = bx - ax, dy = by - ay, t = Math.min(Math.max(((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy || 1), 0), 1);
  return Math.hypot(x - ax - dx * t, y - ay - dy * t);
}

/** O que está sob o ponto (px da tela), do que fica por cima para o que fica por baixo. */
function pick(sx, sy) {
  if (!scene) return null;
  const x = (sx - view.panX) / view.zoom, y = (sy - view.panY) / view.zoom, reach = 5 / view.zoom;
  let best = null, bestD = Infinity;
  for (let i = 0; i < shown.vehicles.length; i += 5) {
    const v = shown.vehicles[i], dx = x - shown.vehicles[i + 1], dy = y - shown.vehicles[i + 2], h = shown.vehicles[i + 3];
    const along = dx * Math.cos(h) + dy * Math.sin(h), across = -dx * Math.sin(h) + dy * Math.cos(h);
    if (Math.abs(along) <= replay.length[v] / 2 + reach && Math.abs(across) <= replay.width[v] / 2 + reach && Math.hypot(dx, dy) < bestD) {
      bestD = Math.hypot(dx, dy);
      best = { type: 'vehicle', v };
    }
  }
  if (best) return best;
  for (let i = 0; i < scene.signals.length; i++) {
    const s = scene.signals[i];
    if (distanceToSegment(x, y, s.a[0], s.a[1], s.b[0], s.b[1]) <= reach + 1) return { type: 'signal', i };
  }
  for (const m of scene.measurements)
    for (const b of m.bars ?? [])
      if (distanceToSegment(x, y, b[0], b[1], b[2], b[3]) <= reach + 1) return { type: 'measurement', m };

  const dpr = window.devicePixelRatio || 1;
  ctx.setTransform(dpr * view.zoom, 0, 0, dpr * view.zoom, dpr * view.panX, dpr * view.panY);
  // Dentro do contorno, ou a poucos pixels dele (de longe, uma via tem só uns pixels de largura).
  ctx.lineWidth = 2 * reach;
  const inside = path => ctx.isPointInPath(path, sx * dpr, sy * dpr) || ctx.isPointInStroke(path, sx * dpr, sy * dpr);
  for (const h of shown.hulls) if (inside(h.path)) return { type: 'hull', slot: h.slot };
  for (const m of scene.measurements) if (m.areaPath && inside(m.areaPath)) return { type: 'measurement', m };
  for (const c of scene.connectors) if (inside(c.outlinePath)) return { type: 'connector', road: c };
  for (const l of scene.links) if (inside(l.outlinePath)) return { type: 'link', road: l };
  return null;
}

function select(what) {
  selected = what;
  dirty = true;
}

const number = v => v == null ? '—' : v.toLocaleString('pt-BR', { maximumFractionDigits: Math.abs(v) >= 100 ? 0 : 1 });
const lanes = n => `${n} faixa${n === 1 ? '' : 's'}`;

/** Título e linhas do cartão do objeto escolhido; null se ele não está mais no mapa. */
function describe(sel) {
  const res = results[current];
  if (sel.type === 'vehicle') {
    const i = indexOfShown(sel.v);
    if (i < 0) return null;                      // saiu da rede
    const kmh = shown.vehicles[i + 4] * 3.6;
    return [replay.truck[sel.v] ? 'Caminhão' : 'Carro', [kmh < 0.5 ? 'Parado' : `${Math.round(kmh)} km/h`, `${number(replay.length[sel.v])} m de comprimento`]];
  }
  if (sel.type === 'signal') return ['Semáforo', [`Agora: ${SIGNAL_NAME[replay.signals[sel.i]?.[shown.frame] ?? 0]}`]];
  if (sel.type === 'connector') return [sel.road.name || 'Conector', [`Conector · ${lanes(sel.road.centers.length)} · ${Math.round(sel.road.axisLine.len)} m`]];
  if (sel.type === 'link') {
    const r = sel.road, lines = [`${r.water ? 'Travessia de balsa' : 'Via'} · ${lanes(r.centers.length)} · ${Math.round(r.axisLine.len)} m`];
    const link = res?.links?.find(l => (l.id ?? 0) === (r.id ?? 0));
    if (link && !r.water) {
      if (link.volumeVph != null) lines.push(`Volume: ${number(link.volumeVph)} veíc/h`);
      if (link.meanSpeedKmh != null) lines.push(`Velocidade média: ${number(link.meanSpeedKmh)} km/h`);
      if (link.delayPerVehicle != null) lines.push(`Atraso: ${number(link.delayPerVehicle)} s/veíc`);
    }
    return [r.name || 'Via', lines];
  }
  if (sel.type === 'hull') {
    const h = shown.hulls.find(x => x.slot === sel.slot);
    if (!h) return null;
    const lines = [h.moving ? 'Navegando' : 'Atracada'];
    if (h.aboard != null) lines.push(`${h.aboard} veículo${h.aboard === 1 ? '' : 's'} a bordo`);
    const m = res?.measurements?.find(x => x.kind === 'ferry' && (x.id ?? 0) === (h.ferry.id ?? 0));
    for (const ind of m?.total ?? []) if (ind.value != null && ['trips', 'vehicles', 'occupancy', 'meanWait'].includes(ind.key)) lines.push(`${ind.label}: ${number(ind.value)}`);
    return [h.ferry.name || 'Balsa', lines];
  }
  if (sel.type === 'measurement') {
    const m = res?.measurements?.find(x => x.kind !== 'ferry' && (x.id ?? 0) === sel.m.id);
    const kind = m?.kindName ?? { count: 'Contagem', queue: 'Fila', travelTime: 'Tempo de viagem' }[sel.m.kind];
    const lines = [kind];
    if (m) {
      const now = m.intervals.find(iv => time >= iv.begin && time < iv.end) ?? (time >= replay.end ? m.intervals.at(-1) : null);
      m.total.forEach((ind, k) => {
        if (ind.value == null && now?.values[k] == null) return;
        lines.push(`${ind.label}: ${number(ind.value)}` + (now ? ` · agora ${number(now.values[k])}` : ''));
      });
      if (now) lines.push(`"Agora" é o intervalo ${clock(now.begin).slice(0, 5)}–${clock(now.end).slice(0, 5)}`);
    }
    return [sel.m.name || kind, lines];
  }
  return null;
}

let shownCard = '';
function showSelection() {
  const card = $('escolhido'), text = selected ? describe(selected) : null;
  if (selected && !text) selected = null;
  const key = text ? JSON.stringify(text) : '';
  if (key === shownCard) return;
  shownCard = key;
  card.hidden = !text;
  if (!text) return;
  $('escolhido-titulo').textContent = text[0];
  $('escolhido-linhas').replaceChildren(...text[1].map(line => Object.assign(document.createElement('li'), { textContent: line })));
}
$('escolhido-fechar').onclick = () => select(null);

// ---------------------------------------------------------------- resultados

function loadResults(index) {
  const file = manifest.scenarios[index].results;
  if (!file || results[index]) return;
  results[index] = fetch(base + file).then(r => r.ok ? r.json() : null).catch(() => null).then(json => {
    results[index] = json;
    dirty = true;
    if (!$('painel').hidden) renderResults();
    return json;
  });
}

/** Tabela de resultados: uma coluna por cenário; em cada linha, o melhor valor em destaque. */
function renderResults() {
  const body = $('painel-corpo'), names = manifest.scenarios.map(s => s.name);
  const sets = results.map(r => r && typeof r.then !== 'function' ? r : null);
  if (sets.every(s => !s)) { body.textContent = 'Carregando os resultados…'; return; }
  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
  const table = el('table'), head = el('tr');
  head.append(el('th', null, 'Indicador'));
  names.forEach((n, i) => head.append(el('th', i === current ? 'num atual' : 'num', n)));
  table.append(head);

  const section = title => { const tr = el('tr', 'grupo'); const th = el('th', null, title); th.colSpan = names.length + 1; tr.append(th); table.append(tr); };
  const row = (label, values, lowerIsBetter) => {
    const known = values.filter(v => v != null);
    if (known.length === 0) return;
    const best = known.length > 1 && new Set(known).size > 1 ? (lowerIsBetter ? Math.min(...known) : Math.max(...known)) : null;
    const tr = el('tr');
    tr.append(el('td', null, label));
    values.forEach(v => tr.append(el('td', v != null && v === best ? 'num melhor' : 'num', number(v))));
    table.append(tr);
  };

  section('Rede inteira');
  const first = sets.find(s => s);
  for (const ind of first.network) {
    const values = sets.map(s => s?.network.find(x => x.key === ind.key)?.value ?? null);
    if (['Teleports', 'Collisions', 'NotInserted'].includes(ind.key) && values.every(v => !v)) continue;   // só aparecem quando há algum
    row(ind.label, values, ind.lowerIsBetter);
  }
  // Medições com o mesmo nome e tipo em cenários diferentes comparam entre si.
  const seen = new Set();
  for (const s of sets) for (const m of s?.measurements ?? []) {
    const key = m.kind + '|' + m.name;
    if (seen.has(key)) continue;
    seen.add(key);
    const same = sets.map(x => x?.measurements.find(y => y.kind === m.kind && y.name === m.name));
    section(`${m.name} · ${m.kindName}`);
    m.total.forEach((ind, k) => row(ind.label, same.map(x => x?.total[k]?.value ?? null), ind.lowerIsBetter));
  }
  body.replaceChildren(table);
  if (names.length > 1) body.append(el('p', 'nota', 'Em verde, o melhor valor de cada linha.'));
  body.append(el('p', 'nota', 'Resultados da simulação mostrada no replay (uma rodada). Clique numa via, medição ou balsa no mapa para ver os números dela.'));
}

/** Dica da primeira visita: um balão sob o botão Resultados, até a pessoa fechar ou usar o botão. */
const HINT = 'darosa-trafego-dica-resultados';
function placeHint() {
  const hint = $('dica');
  if (hint.hidden) return;
  const b = $('resultados').getBoundingClientRect(), w = hint.offsetWidth;
  const left = Math.min(Math.max(b.left + b.width / 2 - w / 2, 12), innerWidth - w - 12);
  hint.style.left = `${left}px`;
  hint.style.top = `${b.bottom + 10}px`;
  hint.style.setProperty('--seta', `${b.left + b.width / 2 - left}px`);
}
function showHint() {
  try { if (localStorage.getItem(HINT)) return; } catch { /* sem armazenamento: a dica aparece a cada visita */ }
  $('dica').hidden = false;
  placeHint();
}
function closeHint() {
  if ($('dica').hidden) return;
  $('dica').hidden = true;
  try { localStorage.setItem(HINT, '1'); } catch { /* idem */ }
}
$('dica-fechar').onclick = closeHint;
addEventListener('resize', placeHint);

$('resultados').onclick = () => {
  closeHint();
  const panel = $('painel');
  panel.hidden = !panel.hidden;
  if (!panel.hidden) renderResults();
};
$('painel-fechar').onclick = () => { $('painel').hidden = true; };

async function main() {
  if (!slug) return fail('Nenhum projeto escolhido.');
  try {
    const res = await fetch(base + 'projeto.json', { cache: 'no-cache' });
    if (!res.ok) return fail('Projeto não encontrado.');
    manifest = await res.json();
  } catch {
    return fail('Não foi possível carregar o projeto.');
  }
  document.title = `${manifest.title} — daRosa Tráfego`;
  $('titulo').textContent = manifest.title;

  if (manifest.background) {
    const image = new Image();
    image.onload = () => {
      background = { image, x: manifest.background.x ?? 0, y: manifest.background.y ?? 0, mpp: manifest.background.metersPerPixel ?? 1 };
      dirty = true;
    };
    image.src = base + manifest.background.file;
  }

  results = manifest.scenarios.map(() => null);
  if (manifest.scenarios.some(s => s.results)) {
    $('resultados').hidden = false;
    manifest.scenarios.forEach((_, i) => loadResults(i));
  }
  const select = $('cenario'), tabs = $('abas');
  const choose = index => showScenario(index).catch(e => fail(`Não foi possível abrir o cenário: ${e.message}.`));
  manifest.scenarios.forEach((s, i) => {
    select.add(new Option(s.name, i));
    const tab = document.createElement('button');
    tab.type = 'button';
    tab.textContent = s.name;
    tab.onclick = () => choose(i);
    tabs.append(tab);
  });
  select.onchange = () => choose(Number(select.value));

  requestAnimationFrame(tick);
  try {
    await showScenario(0);
  } catch (e) {
    fail(`Não foi possível abrir a simulação: ${e.message}.`);
  }
}

main();
