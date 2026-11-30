#!/usr/bin/env node
// Visual check for the desktop icons, because WPF can't render on Linux.
// Turns the Geometry resources in src/SabhaMujic.Desktop/Themes/Icons.xaml into SVG (WPF's path mini-language is SVG path
// syntax plus an optional F0/F1 fill-rule prefix), lays every icon out at 24 px and 48 px, labelled, on the dark and the
// light theme background (colours read from Themes/Dark.xaml and Themes/Light.xaml), and renders the sheet with
// Playwright/Chromium.
//
// Usage: node tests/SabhaMujic.Desktop.Tests/Tools/icon-contact-sheet.cjs <output.png> [output.html]
'use strict';

const fs = require('fs');
const path = require('path');

const repo = path.resolve(__dirname, '..', '..', '..');
const themes = path.join(repo, 'src', 'SabhaMujic.Desktop', 'Themes');
const STROKE = 1.75; // Controls/Icon.cs default, in 24-unit space

function readIcons() {
  const xaml = fs.readFileSync(path.join(themes, 'Icons.xaml'), 'utf8');
  const icons = new Map();
  const re = /<Geometry\s+x:Key="Icon\.([A-Za-z0-9]+)(\.Fill)?"\s*>([^<]*)<\/Geometry>/g;
  for (const m of xaml.matchAll(re)) {
    const [, name, fill, raw] = m;
    let data = raw.trim();
    let rule = 'evenodd'; // WPF default (F0)
    const prefix = /^F([01])\s*/.exec(data);
    if (prefix) {
      rule = prefix[1] === '1' ? 'nonzero' : 'evenodd';
      data = data.slice(prefix[0].length);
    }
    const icon = icons.get(name) ?? { name };
    if (fill) icon.fill = { data, rule };
    else icon.stroke = data;
    icons.set(name, icon);
  }
  return [...icons.values()];
}

function color(file, key) {
  const xaml = fs.readFileSync(path.join(themes, file), 'utf8');
  const m = new RegExp(`<Color x:Key="${key}">(#[0-9A-Fa-f]{6})</Color>`).exec(xaml);
  if (!m) throw new Error(`${key} not found in ${file}`);
  return m[1];
}

function svg(icon, size, fg) {
  const parts = [];
  if (icon.stroke) {
    parts.push(`<path d="${icon.stroke}" fill="none" stroke="${fg}" stroke-width="${STROKE}" stroke-linecap="round" stroke-linejoin="round"/>`);
  }
  if (icon.fill) {
    parts.push(`<path d="${icon.fill.data}" fill="${fg}" fill-rule="${icon.fill.rule}" stroke="none"/>`);
  }
  return `<svg width="${size}" height="${size}" viewBox="0 0 24 24" xmlns="http://www.w3.org/2000/svg">${parts.join('')}</svg>`;
}

function sheet(icons) {
  const themesSpec = [
    { label: 'Dark', bg: color('Dark.xaml', 'BgColor'), surface: color('Dark.xaml', 'SurfaceColor'), fg: color('Dark.xaml', 'TextColor'), fg2: color('Dark.xaml', 'Text2Color'), accent: color('Dark.xaml', 'AccentColor'), onAccent: color('Dark.xaml', 'BgColor') },
    { label: 'Light', bg: color('Light.xaml', 'BgColor'), surface: color('Light.xaml', 'SurfaceColor'), fg: color('Light.xaml', 'TextColor'), fg2: color('Light.xaml', 'Text2Color'), accent: color('Light.xaml', 'AccentColor'), onAccent: color('Light.xaml', 'BgColor') },
  ];
  const panels = themesSpec.map((t) => {
    const cells = icons.map((icon) => `
      <div class="cell" style="border-color:${t.surface}">
        <div class="glyphs">
          <span class="g24">${svg(icon, 24, t.fg)}</span>
          <span class="g48">${svg(icon, 48, t.fg)}</span>
          ${icon.fill ? `<span class="accent" style="background:${t.accent}">${svg(icon, 22, t.onAccent)}</span>` : ''}
        </div>
        <div class="label" style="color:${t.fg2}">${icon.name}</div>
      </div>`).join('');
    return `<section style="background:${t.bg};color:${t.fg}"><h2>${t.label} theme · 24 px and 48 px${''}</h2><div class="grid">${cells}</div></section>`;
  }).join('');
  return `<!doctype html><html><head><meta charset="utf-8"><title>SabhaMujic desktop icons</title><style>
    body{margin:0;font:13px/1.3 system-ui,sans-serif}
    section{padding:18px 20px 22px}
    h2{margin:0 0 14px;font-size:15px;font-weight:600}
    .grid{display:grid;grid-template-columns:repeat(8,1fr);gap:10px}
    .cell{border:1px solid;border-radius:10px;padding:10px 8px 8px;display:flex;flex-direction:column;align-items:center;gap:6px}
    .glyphs{display:flex;align-items:center;gap:12px;height:52px}
    .accent{display:inline-flex;align-items:center;justify-content:center;width:40px;height:40px;border-radius:50%}
    .label{font-size:11px}
    svg{display:block}
  </style></head><body>${panels}</body></html>`;
}

async function main() {
  const [out, htmlOut] = process.argv.slice(2);
  if (!out) {
    console.error('usage: icon-contact-sheet.cjs <output.png> [output.html]');
    process.exit(2);
  }
  const icons = readIcons();
  if (icons.length === 0) throw new Error('no Icon.* geometries found');
  const html = sheet(icons);
  if (htmlOut) fs.writeFileSync(htmlOut, html);
  const { chromium } = require('playwright');
  const browser = await chromium.launch();
  try {
    const page = await browser.newPage({ viewport: { width: 1200, height: 800 }, deviceScaleFactor: 2 });
    await page.setContent(html);
    await page.screenshot({ path: out, fullPage: true });
  } finally {
    await browser.close();
  }
  console.log(`${icons.length} icons -> ${out}`);
}

main().catch((e) => {
  console.error(e);
  process.exit(1);
});
