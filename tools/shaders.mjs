// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Compiles the pixel shaders of the editor preview (settings/Shaders/PictureFx.hlsl), one file per entry point.
// Needs fxc.exe from the Windows SDK. Run from the repo root after every change: node tools/shaders.mjs
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';

const kits = 'C:/Program Files (x86)/Windows Kits/10/bin';
const version = readdirSync(kits).filter(v => existsSync(`${kits}/${v}/x64/fxc.exe`)).sort().pop();
if (!version) throw new Error('fxc.exe not found: install the Windows SDK');
const source = 'settings/Shaders/PictureFx.hlsl';
for (const [, entry] of readFileSync(source, 'utf8').matchAll(/^float4 (\w+)\(float2 uv : TEXCOORD\) : COLOR/gm)) {
  execFileSync(`${kits}/${version}/x64/fxc.exe`, ['/nologo', '/T', 'ps_3_0', '/E', entry, '/O3', '/Fo', `settings/Shaders/${entry}.ps`, source], { stdio: ['ignore', 'ignore', 'inherit'], windowsHide: true });
  console.log(`${entry}.ps`);
}
