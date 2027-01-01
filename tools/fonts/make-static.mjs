// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// WPF cannot use the weight axis of a variable font and would only fake bold. This script writes one static file per weight.
//   node tools/fonts/make-static.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const src = fs.readFileSync(path.join(here, 'Onest-Variable.ttf'));
const out = path.join(here, '../../settings/Fonts');
const weights = [[400, 'Regular'], [500, 'Medium'], [600, 'SemiBold'], [700, 'Bold']];

const tables = {};
for (let i = 0; i < src.readUInt16BE(4); i++) {
  const p = 12 + i * 16;
  tables[src.toString('latin1', p, p + 4)] = src.subarray(src.readUInt32BE(p + 8), src.readUInt32BE(p + 8) + src.readUInt32BE(p + 12));
}
const { glyf, loca, gvar, hmtx, hhea, head, maxp, fvar } = tables;
if (tables.avar) throw new Error('avar is not supported');
const axis = fvar.readUInt16BE(4);
const [wMin, wDef, wMax] = [4, 8, 12].map(o => fvar.readInt32BE(axis + o) / 65536);
const count = maxp.readUInt16BE(4), longLoca = head.readInt16BE(50) === 1, hCount = hhea.readUInt16BE(34);
const at = i => longLoca ? loca.readUInt32BE(i * 4) : loca.readUInt16BE(i * 2) * 2;
const advance = i => hmtx.readUInt16BE(Math.min(i, hCount - 1) * 4);
const bearing = i => i < hCount ? hmtx.readInt16BE(i * 4 + 2) : hmtx.readInt16BE(hCount * 4 + (i - hCount) * 2);

function readGlyph(i) {
  const g = glyf.subarray(at(i), at(i + 1));
  if (!g.length) return { kind: 'empty', points: [] };
  const contours = g.readInt16BE(0);
  let p = 10;
  if (contours < 0) {
    const parts = [];
    let flags;
    do {
      flags = g.readUInt16BE(p);
      const part = { flags, index: g.readUInt16BE(p + 2) };
      p += 4;
      if (!(flags & 2)) throw new Error('point-matched components are not supported');
      if (flags & 1) { part.x = g.readInt16BE(p); part.y = g.readInt16BE(p + 2); p += 4; }
      else { part.x = g.readInt8(p); part.y = g.readInt8(p + 1); p += 2; }
      const extra = flags & 8 ? 2 : flags & 0x40 ? 4 : flags & 0x80 ? 8 : 0;
      part.scale = g.subarray(p, p + extra);
      p += extra;
      parts.push(part);
    } while (flags & 0x20);
    return { kind: 'composite', parts, points: parts.map(c => ({ x: c.x, y: c.y })) };
  }
  const ends = [];
  for (let c = 0; c < contours; c++, p += 2) ends.push(g.readUInt16BE(p));
  p += 2 + g.readUInt16BE(p);
  const n = ends.length ? ends.at(-1) + 1 : 0, flags = [];
  while (flags.length < n) {
    const f = g[p++];
    flags.push(f);
    if (f & 8) for (let r = g[p++]; r > 0; r--) flags.push(f);
  }
  const axisValues = (short, same) => {
    let v = 0;
    return flags.map(f => {
      if (f & short) v += f & same ? g[p++] : -g[p++];
      else if (!(f & same)) { v += g.readInt16BE(p); p += 2; }
      return v;
    });
  };
  const xs = axisValues(2, 16), ys = axisValues(4, 32);
  return { kind: 'simple', ends, points: xs.map((x, k) => ({ x, y: ys[k], on: flags[k] & 1, overlap: flags[k] & 64 })) };
}

function readPoints(b, p) {
  let n = b[p++];
  if (n === 0) return [null, p];  // all points
  if (n & 128) n = (n & 127) << 8 | b[p++];
  const list = [];
  let v = 0;
  while (list.length < n) {
    const c = b[p++], run = (c & 127) + 1;
    for (let k = 0; k < run; k++) {
      if (c & 128) { v += b.readUInt16BE(p); p += 2; } else v += b[p++];
      list.push(v);
    }
  }
  return [list, p];
}
function readDeltas(b, p, n) {
  const list = [];
  while (list.length < n) {
    const c = b[p++], run = (c & 63) + 1;
    for (let k = 0; k < run; k++) {
      if (c & 128) list.push(0);
      else if (c & 64) { list.push(b.readInt16BE(p)); p += 2; }
      else list.push(b.readInt8(p++));
    }
  }
  return [list, p];
}

const axes = gvar.readUInt16BE(4), sharedAt = gvar.readUInt32BE(8), dataAt = gvar.readUInt32BE(16), longOffsets = gvar.readUInt16BE(14) & 1;
if (axes !== 1) throw new Error('only one axis is supported');
const gvarAt = i => dataAt + (longOffsets ? gvar.readUInt32BE(20 + i * 4) : gvar.readUInt16BE(20 + i * 2) * 2);

/** Fills in the points without their own delta: between two touched neighbors of the contour, as the OpenType specification demands. */
function interpolate(points, ends, given, key) {
  const result = points.map((_, k) => given.get(k)?.[key] ?? 0);
  let start = 0;
  for (const end of ends) {
    const touched = [];
    for (let k = start; k <= end; k++) if (given.has(k)) touched.push(k);
    if (touched.length) for (let t = 0; t < touched.length; t++) {
      const a = touched[t], b = touched[(t + 1) % touched.length];
      const [da, db] = [given.get(a)[key], given.get(b)[key]];
      let [lo, hi, dl, dh] = [points[a][key], points[b][key], da, db];
      if (lo > hi) [lo, hi, dl, dh] = [hi, lo, dh, dl];
      for (let k = a === end ? start : a + 1; k !== b; k = k === end ? start : k + 1) {
        const v = points[k][key];
        result[k] = lo === hi ? (dl === dh ? dl : 0) : v <= lo ? dl : v >= hi ? dh : dl + (dh - dl) * (v - lo) / (hi - lo);
      }
    }
    start = end + 1;
  }
  return result;
}

function moved(i, glyph, w) {
  const all = [...glyph.points, { x: 0, y: 0 }, { x: advance(i), y: 0 }, { x: 0, y: 0 }, { x: 0, y: 0 }];
  const sum = all.map(() => ({ x: 0, y: 0 }));
  const b = gvar.subarray(gvarAt(i), gvarAt(i + 1));
  if (b.length) {
    const tuples = b.readUInt16BE(0);
    let p = 4, d = b.readUInt16BE(2), shared = null;
    if (tuples & 0x8000) [shared, d] = readPoints(b, d);
    for (let t = 0; t < (tuples & 0xfff); t++) {
      const size = b.readUInt16BE(p), index = b.readUInt16BE(p + 2);
      p += 4;
      let peak;
      if (index & 0x8000) { peak = b.readInt16BE(p) / 16384; p += 2; } else peak = gvar.readInt16BE(sharedAt + (index & 0xfff) * 2) / 16384;
      let lo = Math.min(peak, 0), hi = Math.max(peak, 0);
      if (index & 0x4000) { lo = b.readInt16BE(p) / 16384; hi = b.readInt16BE(p + 2) / 16384; p += 4; }
      const scale = peak === 0 || w === peak ? 1 : w <= lo || w >= hi ? 0 : w < peak ? (w - lo) / (peak - lo) : (hi - w) / (hi - peak);
      let q = d, points = shared;
      d += size;
      if (!scale) continue;
      if (index & 0x2000) [points, q] = readPoints(b, q);
      const list = points ?? all.map((_, k) => k);
      let dx, dy;
      [dx, q] = readDeltas(b, q, list.length);
      [dy, q] = readDeltas(b, q, list.length);
      const given = new Map(list.map((k, n) => [k, { x: dx[n], y: dy[n] }]));
      const fill = points && glyph.kind === 'simple';
      const fx = fill ? interpolate(glyph.points, glyph.ends, given, 'x') : null, fy = fill ? interpolate(glyph.points, glyph.ends, given, 'y') : null;
      all.forEach((_, k) => {
        sum[k].x += scale * (fill && k < glyph.points.length ? fx[k] : given.get(k)?.x ?? 0);
        sum[k].y += scale * (fill && k < glyph.points.length ? fy[k] : given.get(k)?.y ?? 0);
      });
    }
  }
  const n = glyph.points.length, left = sum[n].x;
  return {
    points: all.slice(0, n).map((v, k) => ({ ...v, x: Math.round(v.x + sum[k].x - (glyph.kind === 'simple' ? left : 0)), y: Math.round(v.y + sum[k].y) })),
    advance: Math.round(advance(i) + sum[n + 1].x - left),
  };
}

const i16 = v => { const b = Buffer.alloc(2); b.writeInt16BE(v); return b; };
const u16 = v => { const b = Buffer.alloc(2); b.writeUInt16BE(v); return b; };
const pad = (b, n = 4) => b.length % n ? Buffer.concat([b, Buffer.alloc(n - b.length % n)]) : b;

function build(weight, style) {
  const w = weight >= wDef ? (weight - wDef) / (wMax - wDef) : (weight - wDef) / (wDef - wMin);
  const glyphs = Array.from({ length: count }, (_, i) => { const g = readGlyph(i); return { ...g, ...moved(i, g, w) }; });
  const boxes = [];
  const box = i => boxes[i] ??= (() => {
    const g = glyphs[i];
    let pts = g.points;
    if (g.kind === 'composite') pts = g.parts.flatMap((c, k) => {
      const s = c.scale, f = o => s.readInt16BE(o) / 16384;
      const [a, b, cc, d] = s.length === 2 ? [f(0), 0, 0, f(0)] : s.length === 4 ? [f(0), 0, 0, f(2)] : s.length === 8 ? [f(0), f(2), f(4), f(6)] : [1, 0, 0, 1];
      const q = box(c.index);
      return q ? [[q[0], q[1]], [q[2], q[1]], [q[0], q[3]], [q[2], q[3]]].map(([x, y]) => ({ x: Math.round(a * x + cc * y + g.points[k].x), y: Math.round(b * x + d * y + g.points[k].y) })) : [];
    });
    if (!pts.length) return null;
    const xs = pts.map(v => v.x), ys = pts.map(v => v.y);
    return [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)];
  })();
  const data = glyphs.map((g, i) => {
    if (g.kind === 'empty') return Buffer.alloc(0);
    const parts = [i16(g.kind === 'simple' ? g.ends.length : -1), ...(box(i) ?? [0, 0, 0, 0]).map(i16)];
    if (g.kind === 'composite') g.parts.forEach((c, k) => parts.push(u16((c.flags | 1) & ~0x100), u16(c.index), i16(g.points[k].x), i16(g.points[k].y), c.scale));
    else {
      parts.push(...g.ends.map(u16), u16(0), Buffer.from(g.points.map((v, k) => v.on | (k === 0 ? v.overlap : 0))));
      for (const key of ['x', 'y']) { let last = 0; for (const v of g.points) { parts.push(i16(v[key] - last)); last = v[key]; } }
    }
    return pad(Buffer.concat(parts));
  });
  const newLoca = Buffer.alloc((count + 1) * 4);
  let offset = 0;
  data.forEach((d, i) => { newLoca.writeUInt32BE(offset, i * 4); offset += d.length; });
  newLoca.writeUInt32BE(offset, count * 4);

  const newHmtx = Buffer.concat(glyphs.map((g, i) => Buffer.concat([u16(g.advance), i16(box(i)?.[0] ?? 0)])));
  const newHhea = Buffer.from(hhea);
  newHhea.writeUInt16BE(count, 34);
  newHhea.writeUInt16BE(Math.max(...glyphs.map(g => g.advance)), 10);
  const newHead = Buffer.from(head);
  newHead.writeInt16BE(1, 50);
  newHead.writeUInt16BE(weight === 700 ? 1 : 0, 44);
  newHead.writeUInt32BE(0, 8);
  const os2 = Buffer.from(tables['OS/2']);
  os2.writeUInt16BE(weight, 4);
  os2.writeUInt16BE(os2.readUInt16BE(62) & ~0x61 | (weight === 700 ? 0x20 : weight === 400 ? 0x40 : 0), 62);

  const plain = weight === 400 || weight === 700;
  const names = [[1, plain ? 'Onest' : `Onest ${style}`], [2, plain ? style : 'Regular'], [3, `WrenClip;Onest-${style}`], [4, `Onest ${style}`], [6, `Onest-${style}`], [16, 'Onest'], [17, style]];
  const old = tables.name, strings = old.readUInt16BE(4);
  for (let i = 0; i < old.readUInt16BE(2); i++) {  // keep copyright and license
    const r = 6 + i * 12, id = old.readUInt16BE(r + 6);
    if (old.readUInt16BE(r) === 3 && old.readUInt16BE(r + 4) === 0x409 && [0, 5, 13, 14].includes(id)) {
      const raw = Buffer.from(old.subarray(strings + old.readUInt16BE(r + 10), strings + old.readUInt16BE(r + 10) + old.readUInt16BE(r + 8)));
      names.push([id, raw.swap16().toString('utf16le')]);
    }
  }
  names.sort((a, b) => a[0] - b[0]);
  const texts = names.map(n => Buffer.from(n[1], 'utf16le').swap16());
  let textAt = 0;
  const records = names.map(([id], i) => { const r = Buffer.concat([3, 1, 0x409, id, texts[i].length, textAt].map(u16)); textAt += texts[i].length; return r; });
  const name = Buffer.concat([u16(0), u16(names.length), u16(6 + names.length * 12), ...records, ...texts]);

  const set = { ...tables, glyf: Buffer.concat(data), loca: newLoca, hmtx: newHmtx, hhea: newHhea, head: newHead, 'OS/2': os2, name };
  for (const gone of ['fvar', 'gvar', 'HVAR', 'MVAR', 'STAT', 'prep', 'fpgm', 'cvt ']) delete set[gone];
  const tags = Object.keys(set).sort();
  const power = Math.floor(Math.log2(tags.length));
  const header = Buffer.concat([Buffer.from([0, 1, 0, 0]), ...[tags.length, 16 << power, power, (tags.length - (1 << power)) * 16].map(u16)]);
  const sum = b => { let s = 0; const q = pad(b); for (let i = 0; i < q.length; i += 4) s = (s + q.readUInt32BE(i)) >>> 0; return s; };
  const directory = Buffer.alloc(tags.length * 16);
  let pos = 12 + directory.length;
  tags.forEach((t, i) => {
    directory.write(t, i * 16, 'latin1');
    directory.writeUInt32BE(sum(set[t]), i * 16 + 4);
    directory.writeUInt32BE(pos, i * 16 + 8);
    directory.writeUInt32BE(set[t].length, i * 16 + 12);
    pos += pad(set[t]).length;
  });
  const file = Buffer.concat([header, directory, ...tags.map(t => pad(set[t]))]);
  const headAt = directory.readUInt32BE(tags.indexOf('head') * 16 + 8);
  file.writeUInt32BE((0xB1B0AFBA - sum(file)) >>> 0, headAt + 8);
  fs.writeFileSync(path.join(out, `Onest-${style}.ttf`), file);
  console.log(`Onest-${style}.ttf: ${file.length} bytes, width of H ${glyphs[40].advance}`);
}
for (const [weight, style] of weights) build(weight, style);
