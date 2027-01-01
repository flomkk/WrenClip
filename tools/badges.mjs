// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Draws the badges at the top of README.md into docs/images/badges and puts the version into the download links there.
// The version comes from the file VERSION.
// Usage: node tools/badges.mjs          writes the badges
//        node tools/badges.mjs --check  only checks whether they are up to date
//        node tools/badges.mjs --downloads <file>  draws only the download count, run by .github/workflows/downloads.yml
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const out = path.join(root, 'docs', 'images', 'badges');
const version = fs.readFileSync(path.join(root, 'VERSION'), 'utf8').trim();

const gray = { fill: '#4A4D56', text: '#F4F4F5' };
const badges = [
  { file: 'version', label: 'Version', value: version, fill: '#FCAF17', text: '#17130A' },
  { file: 'windows', label: 'Windows', value: '10, 11', ...gray },
  { file: 'license', label: 'License', value: 'GPL v3', ...gray },
  { file: 'made-with', label: 'Made with', value: 'C++20 and .NET 9', ...gray },
  { file: 'languages', label: 'Languages', value: 'EN, DE', ...gray },
  { file: 'issues', label: 'Issues', value: 'welcome', fill: '#2F9E58', text: '#FFFFFF' },
];

// Text widths at 12 px. textLength in the SVG forces them, so a badge looks the same with every font.
const width = s => Math.round([...s].reduce((sum, c) =>
  sum + (/[ .,ilIjt1]/.test(c) ? 3.9 : /[mwMW]/.test(c) ? 10 : /[A-Z+]/.test(c) ? 8 : 6.7), 0));

function draw({ label, value, fill, text }) {
  const a = width(label), b = width(value), left = a + 18, all = left + b + 18;
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${all}" height="24" viewBox="0 0 ${all} 24" role="img" aria-label="${label}: ${value}">
<title>${label}: ${value}</title>
<clipPath id="r"><rect width="${all}" height="24" rx="6"/></clipPath>
<g clip-path="url(#r)"><rect width="${left}" height="24" fill="#292A2F"/><rect x="${left}" width="${all - left}" height="24" fill="${fill}"/></g>
<g font-family="Segoe UI, -apple-system, Helvetica, Arial, sans-serif" font-size="12" font-weight="600">
<text x="9" y="16.2" fill="#F4F4F5" textLength="${a}">${label}</text>
<text x="${left + 9}" y="16.2" fill="${text}" textLength="${b}">${value}</text>
</g>
</svg>
`;
}

// What people download themselves: the installer and the ZIP without installer. WrenClip-Update.exe, which the
// updater fetches (since 0.6.17), latest.json, checksums and source code do not count
// Only the newest release stays on GitHub. Downloads of the deleted ones (0.6.15 to 0.7.2), counted right before deleting
const deletedReleases = 52;

async function downloads() {
  const repository = process.env.GITHUB_REPOSITORY ?? 'flomkk/WrenClip', token = process.env.GITHUB_TOKEN;
  let sum = deletedReleases;
  for (let page = 1; ; page++) {
    const response = await fetch(`https://api.github.com/repos/${repository}/releases?per_page=100&page=${page}`,
      { headers: { 'User-Agent': 'update-check', ...(token && { Authorization: `Bearer ${token}` }) } });
    if (!response.ok) throw new Error(`GitHub answered ${response.status}`);
    const releases = await response.json();
    for (const asset of releases.filter(r => !r.draft).flatMap(r => r.assets))
      if (/^WrenClip-(Setup(-[\d.]+)?\.exe|[\d.]+-win-x64\.zip)$/.test(asset.name)) sum += asset.download_count;
    if (releases.length < 100) return sum;
  }
}

const target = process.argv.indexOf('--downloads');
if (target > 0) {
  const value = (await downloads()).toLocaleString('en-US');
  fs.writeFileSync(process.argv[target + 1], draw({ label: 'Downloads', value, ...gray }));
  console.log(`Downloads: ${value}`);
  process.exit();
}

const check = process.argv.includes('--check');
let stale = 0;
fs.mkdirSync(out, { recursive: true });
for (const badge of badges) {
  const file = path.join(out, badge.file + '.svg'), svg = draw(badge);
  if (check) {
    if (!fs.existsSync(file) || fs.readFileSync(file, 'utf8') !== svg) { stale++; console.log(`Out of date: ${badge.file}.svg`); }
  } else fs.writeFileSync(file, svg);
}

// The setup carries its version in the name. 0.6.16 was still published as WrenClip-Setup.exe
if (version !== '0.6.16') {
  const file = path.join(root, 'README.md'), text = fs.readFileSync(file, 'utf8'), name = `WrenClip-Setup-${version}.exe`;
  const link = /(https:\/\/github\.com\/[\w.-]+\/[\w.-]+\/releases\/)(?:latest\/download|download\/v[\d.]+)\/WrenClip-Setup(?:-[\d.]+)?\.exe/g;
  const now = text.replace(link, `$1download/v${version}/${name}`).replace(/\[WrenClip-Setup(?:-[\d.]+)?\.exe\]/g, `[${name}]`);
  if (!now.includes(`/${name}`)) throw new Error('README.md has no download link');
  if (check && now !== text) { stale++; console.log('Out of date: README.md'); }
  if (!check && now !== text) fs.writeFileSync(file, now);
}
console.log(check ? `${badges.length} badges, ${stale} out of date` : `${badges.length} badges written, version ${version}`);
process.exitCode = stale ? 1 : 0;
