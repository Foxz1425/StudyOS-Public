// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

// Static host for the PUBLISHED Blazor client (dotnet publish src/StudyLife.Client -o <dir>), used by the
// axe guard. No server, database or account is involved: files come from <dir>/wwwroot, every unknown
// extension-less path falls back to index.html (client-side routing), and /api/* is answered locally
// with the few canned responses the public pages ask for at start-up (everything else: 503, which
// the client already handles when a server is unreachable).

import { createServer } from 'node:http';
import { readFile, stat } from 'node:fs/promises';
import { extname, join, normalize, resolve, sep } from 'node:path';

const root = resolve(process.env.CLIENT_PUBLISH_DIR ?? '../../publish-client', 'wwwroot');
const port = Number(process.env.PORT ?? 5099);

const types = {
  '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8', '.json': 'application/json', '.wasm': 'application/wasm',
  '.woff2': 'font/woff2', '.png': 'image/png', '.svg': 'image/svg+xml', '.ico': 'image/x-icon',
  '.dll': 'application/octet-stream', '.dat': 'application/octet-stream', '.blat': 'application/octet-stream',
  '.webmanifest': 'application/manifest+json', '.map': 'application/json', '.txt': 'text/plain; charset=utf-8',
};

// What the sign-in and registration pages ask for before they render their forms.
const api = {
  'api/auth/methods': { passwordSignIn: true },
  'api/auth/demo': { demo: false },
};

const json = (res, status, body) => {
  res.writeHead(status, { 'content-type': 'application/json', 'cache-control': 'no-store' });
  res.end(JSON.stringify(body));
};

createServer(async (req, res) => {
  const path = decodeURIComponent(new URL(req.url, 'http://x').pathname).replace(/^\/+/, '');
  if (path.startsWith('api/')) {
    return path in api ? json(res, 200, api[path]) : json(res, 503, { error: 'no server in the a11y guard' });
  }
  let file = normalize(join(root, path));
  if (file !== root && !file.startsWith(root + sep)) { res.writeHead(403).end(); return; }
  try {
    if (!(await stat(file)).isFile()) throw new Error('not a file');
  } catch {
    if (extname(path)) { res.writeHead(404).end('not found'); return; }
    file = join(root, 'index.html'); // client-side route
  }
  const body = await readFile(file);
  res.writeHead(200, { 'content-type': types[extname(file)] ?? 'application/octet-stream', 'cache-control': 'no-store' });
  res.end(body);
}).listen(port, '127.0.0.1', () => console.log(`serving ${root} on http://127.0.0.1:${port}`));