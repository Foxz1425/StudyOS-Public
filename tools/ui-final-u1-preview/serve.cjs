// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Tiny static server for the standalone U1 harness. It serves the worktree root so the harness
// loads the exact (not copied) CSS/JS modules that ship with the Blazor client.
const http = require('node:http');
const fs = require('node:fs/promises');
const path = require('node:path');

const root = path.resolve(__dirname, '../..');
const port = Number(process.env.PORT || 54821);
const types = {
    '.html': 'text/html; charset=utf-8',
    '.js': 'text/javascript; charset=utf-8',
    '.mjs': 'text/javascript; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.woff': 'font/woff',
    '.woff2': 'font/woff2',
    '.png': 'image/png',
    '.svg': 'image/svg+xml',
};

http.createServer(async (req, res) => {
    try {
        const requestPath = decodeURIComponent(new URL(req.url, 'http://x').pathname);
        const relative = requestPath === '/'
            ? 'tools/ui-final-u1-preview/index.html'
            : requestPath.replace(/^\/+/, '');
        const file = path.resolve(root, relative);
        if (!file.startsWith(root + path.sep)) {
            res.writeHead(403).end('forbidden');
            return;
        }
        let target = file;
        let stat = await fs.stat(target);
        if (stat.isDirectory()) {
            target = path.join(target, 'index.html');
            stat = await fs.stat(target);
        }
        if (!stat.isFile()) {
            res.writeHead(404).end('not found');
            return;
        }
        const body = await fs.readFile(target);
        res.writeHead(200, {
            'content-type': types[path.extname(target)] || 'application/octet-stream',
            'cache-control': 'no-store',
        });
        res.end(body);
    } catch {
        res.writeHead(404).end('not found');
    }
}).listen(port, '127.0.0.1', () => {
    console.log(`U1 harness: http://127.0.0.1:${port}/tools/ui-final-u1-preview/?clean=1`);
});
