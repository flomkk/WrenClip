// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Draws docs/images/banner.png from the current logo, font and docs/images/gallery.jpg, and the banner and icon for Discord.
// Usage: node tools/banner.mjs <folder for the Discord pictures> [path of firefox.exe]   (run it again when the gallery looks different)
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync } from "node:child_process";
import { fileURLToPath, pathToFileURL } from "node:url";

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), "..");
const discord = process.argv[2], firefox = process.argv[3] ?? "C:/Program Files/Mozilla Firefox/firefox.exe";
if (!discord) { console.error("Usage: node tools/banner.mjs <folder for the Discord pictures> [firefox.exe]"); process.exit(1); }
const data = (file, type) => `data:${type};base64,${fs.readFileSync(path.join(root, file)).toString("base64")}`;
const text = "#F2F2F2", frame = "#0B0B0B", accent = "#FCAF17";

// Same shape as LogoMark in settings/App.xaml
const logo = (eye, style, box = "0 0 64 64") => `<svg viewBox="${box}" style="${style}"><g stroke-width="2" stroke-linejoin="round">
<path d="M5,11H12.5L19.5,32H38V23A10.5,10.5 0 0 1 59,23V33A23,23 0 0 1 36,56C19,56 11,47 9.2,34Z" fill="${text}" stroke="${text}"/>
<circle cx="47" cy="23" r="4.4" fill="${eye}"/><path d="M34,16L23.5,23L34,30Z" fill="${accent}" stroke="${accent}"/></g></svg>`;
const fonts = ["Medium:500", "Bold:700"].map((f) => f.split(":")).map(([n, w]) => `@font-face{font-family:Onest;font-weight:${w};src:url(${data(`settings/Fonts/Onest-${n}.ttf`, "font/ttf")})}`).join("");
const page = (body) => `<!doctype html><meta charset="utf-8"><style>${fonts}*{margin:0;box-sizing:border-box}body{background:${frame};color:${text};font-family:Onest;font-weight:500;overflow:hidden;position:relative;height:100vh}
body>*{position:absolute}.key{display:inline-block;height:84px;line-height:80px;padding:0 30px;margin-right:16px;border-radius:12px;background:#2A2A2A;border:2px solid #3A3A3A;font-size:38px}.big{height:136px;line-height:130px;padding:0 50px;margin-right:26px;border-width:3px;border-radius:20px;font-size:64px}.main{background:${accent};border-color:${accent};color:#1A1200;font-weight:700}</style><body>${body}`;

const pictures = [
  { file: path.join(root, "docs/images/banner.png"), width: 2560, height: 1120, round: 36, html: page(`
${logo(frame, "left:128px;top:196px;width:172px;height:144px", "4 10 56 47")}
<div style="left:122px;top:392px;font-size:158px;line-height:1;font-weight:700;letter-spacing:-4px">WrenClip</div>
<div style="left:128px;top:606px;font-size:50px;line-height:68px">Something great just happened?<br>Press a key and keep it.</div>
<div style="left:128px;top:812px;white-space:nowrap"><span class="key">Ctrl</span><span class="key">Alt</span><span class="key main">F10</span></div>
<div style="left:1092px;top:108px;width:1500px;height:1040px;border:2px solid #3A3A3A;border-radius:16px 0 0 0;overflow:hidden;background:url(${data("docs/images/gallery.jpg", "image/jpeg")}) 0 0/1800px auto no-repeat"></div>`) },
  // Discord puts the profile picture over the lower left corner
  { file: path.join(discord, "WrenClip banner.png"), width: 2040, height: 720, html: page(`
<div style="left:796px;top:134px;font-size:262px;line-height:1;font-weight:700;letter-spacing:-7px;white-space:nowrap">WrenClip</div>
<div style="left:804px;top:460px;white-space:nowrap"><span class="key big">Ctrl</span><span class="key big">Alt</span><span class="key big main">F10</span></div>`) },
  { file: path.join(discord, "WrenClip icon.png"), width: 1024, height: 1024, html: page(`<div style="inset:0;background:#212121"></div>
${logo("#212121", "left:152px;top:135px;width:720px;height:720px")}`) },
];

const temp = fs.mkdtempSync(path.join(os.tmpdir(), "wrenclip-banner-"));
try {
  for (const [i, p] of pictures.entries()) {
    const html = path.join(temp, `${i}.html`);
    fs.writeFileSync(html, p.html);
    execFileSync(firefox, ["--headless", "--no-remote", "--profile", fs.mkdtempSync(path.join(temp, "p")), `--window-size=${p.width},${p.height}`, "--screenshot", path.resolve(p.file), pathToFileURL(html).href], { stdio: "ignore", timeout: 60000, windowsHide: true });
    if (p.round) {  // transparent corners
      const quoted = path.resolve(p.file).replaceAll("'", "''");
      execFileSync("powershell", ["-NoProfile", "-Command", `Add-Type -AssemblyName System.Drawing; $f='${quoted}'; $s=New-Object Drawing.Bitmap (New-Object IO.MemoryStream (,[IO.File]::ReadAllBytes($f))); $s.SetResolution(96,96); $w=$s.Width; $h=$s.Height; $d=${p.round * 2}
$o=New-Object Drawing.Bitmap $w,$h; $o.SetResolution(96,96); $g=[Drawing.Graphics]::FromImage($o); $g.SmoothingMode='AntiAlias'; $g.PixelOffsetMode='Half'; $r=New-Object Drawing.Drawing2D.GraphicsPath
$r.AddArc(0,0,$d,$d,180,90); $r.AddArc($w-$d,0,$d,$d,270,90); $r.AddArc($w-$d,$h-$d,$d,$d,0,90); $r.AddArc(0,$h-$d,$d,$d,90,90); $r.CloseFigure(); $g.FillPath((New-Object Drawing.TextureBrush $s),$r); $g.Dispose(); $o.Save($f)`], { stdio: "inherit", windowsHide: true });
    }
    console.log(`${p.file}: ${p.width} x ${p.height}, ${Math.round(fs.statSync(p.file).size / 1024)} KB`);
  }
} finally {
  fs.rmSync(temp, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
}
