// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Checks that the core is fully bilingual. Usage: node tools/check-lang.mjs   (exit code 1 on errors)
//  - every translated text (Tr, TrFormat, AvCheck, Fail …) is in the table in src/util/Lang.cpp
//  - both versions have the same placeholders and line breaks at the start
//  - no German text is in the source without a translation (log lines are not checked)
//  - the table contains nothing twice and nothing unused
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'src');
// Developers only, not translated
// launcher/main.cpp is the standalone main process: it does not know the table and picks its two texts itself
const skipFiles = ['launcher/main.cpp', 'util/Lang.cpp', 'app/DiscordIcons.h', 'tools/SelfTest.cpp', 'tools/StorageTest.cpp', 'tools/DatabaseTest.cpp', 'tools/HdrTest.cpp'];
// Calls that translate their text argument themselves
const translators = new Set(['Tr', 'TrFormat', 'AvCheck', 'Check', 'Fail', 'ThrowNet', 'handleError', 'command']);
// Only ends up in the log or is part of the key name table, plus comparison values of the configuration
const ignored = [
  ['config/Config.cpp', /^Aufgenommen mit WrenClip$/], ['tools/Commands.cpp', /^Aufgenommen mit WrenClip$/],  // compared with the stored description
  ['app/Hotkeys.cpp', /^Bild[↑↓]$/], ['app/Temperatures.cpp', /^CPU Die/], ['audio/WasapiSource.cpp', /^kein Signal$/], ['audio/WasapiSource.h', /^System-Ton$/],
  ['config/Config.cpp', /ungültiger Wert|liegt außerhalb|höchstens|Geräte möglich|doppelter Eintrag|wird ignoriert/],
  ['pipeline/CaptureSession.cpp', /^, Ton: |^\{\} Frames, /], ['app/App.cpp', /^(public|unlisted)$/],
];
const german = /[äöüßÄÖÜ]|\b(der|die|das|und|oder|nicht|kein|keine|ist|wird|wurde|von|mit|für|auf|im|zu|Fehler|Datei|Aufnahme|Ton|Bild|Spur|Einstellungen|beenden|speichern|lesen|Bereit|fehlgeschlagen|Sekunden|Minuten|Stunden)\b/i;

function literals(text) {
  const out = [];
  const calls = [];  // names of the open brackets
  let i = 0, line = 1, word = '', last = null;
  while (i < text.length) {
    const c = text[i];
    if (c === '\n') { line++; i++; continue; }
    if (text.startsWith('//', i)) { while (i < text.length && text[i] !== '\n') i++; continue; }
    if (text.startsWith('/*', i)) { const e = text.indexOf('*/', i); line += text.slice(i, e).split('\n').length - 1; i = e + 2; continue; }
    if (c === "'") { i++; while (i < text.length && text[i] !== "'") i += text[i] === '\\' ? 2 : 1; i++; last = null; word = ''; continue; }
    if (c === '"' && text[i - 1] === 'R') {  // raw text R"x(…)x"
      const open = text.indexOf('(', i), end = text.indexOf(')' + text.slice(i + 1, open) + '"', open);
      out.push(last = { value: text.slice(open + 1, end), line, calls: [...calls] });
      line += last.value.split('\n').length - 1; i = text.indexOf('"', end) + 1; word = ''; continue;
    }
    if (c === '"') {
      let j = i + 1; while (j < text.length && text[j] !== '"') j += text[j] === '\\' ? 2 : 1;
      const value = text.slice(i + 1, j);
      if (last) last.value += value;  // adjacent literals belong together
      else out.push(last = { value, line, calls: [...calls] });
      i = j + 1; word = ''; continue;
    }
    if (/\w/.test(c)) {
      let j = i; while (/\w/.test(text[j] ?? '') || (/\d/.test(c) && text[j] === "'")) j++;  // also 10'000
      const w = text.slice(i, j);
      if (!(text[j] === '"' && /^(L|u8|R|LR)$/.test(w))) { word = text.slice(Math.max(0, i - 2), i) === '::' ? word + '::' + w : w; last = null; }
      i = j; continue;
    }
    if (c === '(') { calls.push(word); word = ''; last = null; }
    else if (c === ')') { calls.pop(); word = ''; last = null; }
    else if (c === ':') { last = null; if (text[i + 1] !== ':' && text[i - 1] !== ':') word = ''; }
    else if (!/\s/.test(c)) { word = ''; last = null; }
    i++;
  }
  return out;
}

const problems = [];
const table = new Map();
const langText = fs.readFileSync(path.join(root, 'util/Lang.cpp'), 'utf8');
for (const m of langText.matchAll(/^ {4}LC_TEXT\(\s*((?:"(?:[^"\\]|\\.)*"\s*)+),\s*((?:"(?:[^"\\]|\\.)*"\s*)+)\)/gm)) {
  const join = s => [...s.matchAll(/"((?:[^"\\]|\\.)*)"/g)].map(x => x[1]).join('');
  const [de, en] = [join(m[1]), join(m[2])];
  if (table.has(de)) problems.push(`Lang.cpp: duplicate: "${de}"`);
  table.set(de, { en, used: false });
  const holes = s => (s.match(/\{[^}]*\}/g) ?? []).join(' ');
  if (holes(de) !== holes(en)) problems.push(`Lang.cpp: different placeholders: "${de}" / "${en}"`);
  if (de.startsWith('\\n') !== en.startsWith('\\n')) problems.push(`Lang.cpp: different line break: "${de}" / "${en}"`);
  if (german.test(en.replace(/\bdie\b/gi, ''))) problems.push(`Lang.cpp: English looks German: "${en}"`);
}
if (table.size !== (langText.match(/^ {4}LC_TEXT\(/gm) ?? []).length - problems.filter(p => p.includes('duplicate')).length)
  problems.push('Lang.cpp: not all table rows readable');

let checked = 0;
for (const rel of fs.readdirSync(root, { recursive: true }).map(f => f.replaceAll('\\', '/'))) {
  if (!/\.(cpp|h)$/.test(rel) || skipFiles.includes(rel)) continue;
  for (const { value, line, calls } of literals(fs.readFileSync(path.join(root, rel), 'utf8'))) {
    const entry = table.get(value);
    if (entry) entry.used = true;
    if (calls.some(c => /^log::/.test(c) || c === 'static_assert')) continue;
    if (ignored.some(([file, pattern]) => file === rel && pattern.test(value))) continue;
    const translated = calls.some(c => translators.has(c));
    if (translated) checked++;
    // AvCheck and similar calls may contain English function names
    const direct = ['Tr', 'TrFormat'].includes(calls.at(-1));
    if (!entry && (direct || german.test(value))) problems.push(`${rel}:${line}: ${translated ? 'translation missing' : 'German text without Tr()'}: "${value}"`);
    else if (entry && !translated) problems.push(`${rel}:${line}: is in the table but not translated here: "${value}"`);
  }
}
for (const [de, { used }] of table) if (!used) problems.push(`Lang.cpp: unused: "${de}"`);

console.log(problems.join('\n') || 'No problems');
console.log(`${table.size} texts in the table, ${checked} translated places, ${problems.length} problems`);
process.exit(problems.length ? 1 : 0);
