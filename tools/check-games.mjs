// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Checks games/games.txt: node tools/check-games.mjs
import { readFileSync } from "node:fs";

const text = readFileSync(new URL("../games/games.txt", import.meta.url), "utf8");
const errors = [], keys = new Map(), programs = new Map(), steam = new Map();
let version = 0, games = 0, ignored = 0;
if (text.includes("\r")) errors.push("line ends must be LF");
if (Buffer.byteLength(text) > 1024 * 1024) errors.push("larger than 1 MB, WrenClip would refuse it");

text.split("\n").forEach((line, index) => {
  const at = `line ${index + 1}`;
  line = line.trim();
  if (!line || line.startsWith("#")) return;
  const v = /^version (\d+)$/.exec(line);
  if (v) return void (version = Number(v[1]));
  const parts = line.split("|").map(p => p.trim());
  if (parts.length < 3 || parts.length > 4) return void errors.push(`${at}: 3 or 4 columns expected`);
  const [key, name, files, number = ""] = parts;
  if (key !== "-" && !/^[a-z0-9]+(-[a-z0-9]+)*$/.test(key)) errors.push(`${at}: key "${key}"`);
  if (/^(steam|app)-/.test(key)) errors.push(`${at}: keys starting with steam- and app- are assigned by WrenClip`);
  if (!name || name.length > 80) errors.push(`${at}: name`);
  if (key === "-") ignored++;
  else {
    games++;
    if (keys.has(key)) errors.push(`${at}: key "${key}" already in line ${keys.get(key)}`);
    keys.set(key, index + 1);
  }
  for (const file of files ? files.split(",").map(f => f.trim()) : []) {
    if (!/^([^\\/:*?"<>|]+\/)?[^\\/:*?"<>|]+\.exe$/i.test(file)) errors.push(`${at}: program "${file}"`);
    const low = file.toLowerCase();
    if (programs.has(low)) errors.push(`${at}: "${file}" already in line ${programs.get(low)}`);
    programs.set(low, index + 1);
  }
  for (const id of number ? number.split(",").map(n => n.trim()) : []) {
    if (!/^\d+$/.test(id)) errors.push(`${at}: Steam number "${id}"`);
    if (steam.has(id)) errors.push(`${at}: Steam number ${id} already in line ${steam.get(id)}`);
    steam.set(id, index + 1);
  }
  if (!files && !number) errors.push(`${at}: neither a program file nor a Steam number`);
});
if (!version) errors.push("version is missing");
for (const e of errors) console.log("ERROR", e);
console.log(`Game list version ${version}: ${games} games, ${programs.size} program files, ${ignored} groups that are never a game`);
process.exit(errors.length ? 1 : 0);
