import * as esbuild from 'esbuild';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const srcDir = path.join(__dirname, 'src');
const distDir = path.join(__dirname, 'dist');

const APPS = [
  { name: 'task', title: 'Cyberdyne Task', entry: 'task.ts' },
  { name: 'asset', title: 'Cyberdyne Asset', entry: 'asset.ts' },
];

await mkdir(distDir, { recursive: true });
const sharedCss = await readFile(path.join(srcDir, 'styles.css'), 'utf8');

// MCP apps run in isolated documents. Scope the web theme to inline cards.
const webCss = await readFile(path.join(__dirname, '../wwwroot/app.css'), 'utf8');
const tokens = webCss.match(/:root\s*\{([^}]+)\}/)?.[1];
if (!tokens) throw new Error('Missing Cyberdyne theme tokens');
const inlineCss = await readFile(path.join(srcDir, 'inline.css'), 'utf8');

for (const app of APPS) {
  const css = app.name === 'task'
    ? sharedCss + '\n.inline-task {' + tokens + '}\n' + inlineCss
    : sharedCss;
  const result = await esbuild.build({
    entryPoints: [path.join(srcDir, app.entry)],
    bundle: true,
    loader: { '.svg': 'text' },
    minify: true,
    format: 'iife',
    target: ['es2022'],
    write: false,
  });

  const js = result.outputFiles[0].text;
  // Escape closing script tags inside JS string literals so inline <script> stays valid HTML.
  const safeJs = js.replace(/<\/script>/gi, '<\\/script>');
  const html = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>${app.title}</title>
<style>${css}</style>
</head>
<body>
<div id="app"></div>
<script>${safeJs}</script>
</body>
</html>
`;

  const outPath = path.join(distDir, `${app.name}.html`);
  await writeFile(outPath, html, 'utf8');
  console.log(`Built ${path.relative(__dirname, outPath)} (${(Buffer.byteLength(html, 'utf8') / 1024).toFixed(1)} KiB)`);
}
