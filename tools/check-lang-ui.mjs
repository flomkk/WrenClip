// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Checks the texts of the UI: every text from {local:T '…'}, L.T("…") and L.F("…") needs an English version in
// settings/Lang.en.json with the same placeholders. Usage: node tools/check-lang-ui.mjs   (exit code 1 on errors)
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const dir = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'settings');
const table = JSON.parse(fs.readFileSync(path.join(dir, 'Lang.en.json'), 'utf8'));
const xml = s => s.replace(/\\(.)/g, '$1').replace(/&quot;/g, '"').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&#x([0-9A-Fa-f]+);/g, (_, h) => String.fromCodePoint(parseInt(h, 16))).replace(/&amp;/g, '&');
const used = new Map();
for (const file of fs.readdirSync(dir).filter(f => /\.(xaml|cs)$/.test(f))) {
  const text = fs.readFileSync(path.join(dir, file), 'utf8');
  for (const m of text.matchAll(/\{local:T '((?:[^'\\]|\\.)*)'\}/g)) used.set(xml(m[1]), file);
  for (const m of text.matchAll(/\bL\.[TF]\("((?:[^"\\]|\\.)*)"/g)) used.set(JSON.parse(`"${m[1]}"`), file);
}
const slots = s => [...new Set(s.match(/\{\d+/g) ?? [])].sort().join();
let problems = 0;
for (const [text, file] of used) {
  if (!(text in table)) { console.log(`${file}: no translation: ${text}`); problems++; }
  else if (slots(text) !== slots(table[text])) { console.log(`${file}: different placeholders: ${text}`); problems++; }
}
console.log(`${used.size} UI texts, ${problems} problems`);
process.exit(problems ? 1 : 0);
