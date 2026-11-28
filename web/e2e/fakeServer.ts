// Test-only HTTP server: serves the built dist/ the way the core does (same origin, index.html rendered per
// response with a fresh nonce, the reference CSP of ADR-008) and answers /api/v1 from the fake core,
// including the two Server-Sent Events streams. Never shipped.
import { randomBytes } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { FakeCore, parseBody, SESSION_COOKIE, type FakeEvent } from '../tests/fakeCore';

const dist = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../dist');
const TYPES: Record<string, string> = {
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.svg': 'image/svg+xml',
};

export function csp(nonce: string): string {
  return [
    "default-src 'self'",
    "script-src 'self'",
    `style-src 'self' 'nonce-${nonce}'`,
    "img-src 'self' blob:",
    "font-src 'self'",
    "connect-src 'self'",
    "worker-src 'self'",
    "frame-ancestors 'none'",
    "base-uri 'none'",
    "form-action 'self'",
  ].join('; ');
}

function cookieOf(req: IncomingMessage): string | undefined {
  const header = req.headers.cookie ?? '';
  return new RegExp(`(?:^|; )${SESSION_COOKIE}=([^;]+)`).exec(header)?.[1];
}

function writeEvent(res: ServerResponse, e: FakeEvent): void {
  res.write(`event: ${e.type}\nid: ${e.id}\ndata: ${e.data}\n\n`);
}

async function body(req: IncomingMessage): Promise<unknown> {
  const chunks: Buffer[] = [];
  for await (const chunk of req) chunks.push(chunk as Buffer);
  const text = Buffer.concat(chunks).toString('utf8');
  return parseBody(text, req.headers['content-type']);
}

export interface RunningServer {
  url: string;
  core: FakeCore;
  /** Ends every open SSE response, as a core going down does. */
  dropStreams: () => void;
  close: () => Promise<void>;
}

export async function startFakeServer(core = new FakeCore()): Promise<RunningServer> {
  const indexTemplate = await readFile(path.join(dist, 'index.html'), 'utf8');
  const open = new Set<ServerResponse>();

  const server: Server = createServer((req, res) => {
    void (async () => {
      const url = new URL(req.url ?? '/', 'http://fake.invalid');
      res.setHeader('X-Content-Type-Options', 'nosniff');
      if (url.pathname.startsWith('/api/v1/')) {
        const authorized = core.authorized(cookieOf(req));
        if (url.pathname === '/api/v1/events' || /\/logs\/stream$/.test(url.pathname)) {
          if (!authorized) {
            res.writeHead(401, { 'Content-Type': 'application/problem+json' }).end('{}');
            return;
          }
          if (core.down || (url.pathname === '/api/v1/events' && core.eventsDown)) {
            res.writeHead(503).end();
            return;
          }
          res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' });
          res.write(': open\n\n');
          open.add(res);
          const attempt = /^\/api\/v1\/attempts\/([^/]+)\/logs\/stream$/.exec(url.pathname)?.[1];
          const stop = attempt
            ? core.subscribeLogs(attempt, (e) => writeEvent(res, e))
            : core.subscribe((e) => writeEvent(res, e));
          req.on('close', () => {
            stop();
            open.delete(res);
          });
          return;
        }
        const answer = core.handle({
          method: req.method ?? 'GET',
          path: url.pathname,
          query: url.searchParams,
          header: (name) => {
            const v = req.headers[name.toLowerCase()];
            return typeof v === 'string' ? v : null;
          },
          cookie: cookieOf(req),
          body: req.method === 'GET' ? undefined : await body(req),
        });
        res.writeHead(answer.status, { 'Content-Type': 'application/json', ...answer.headers });
        res.end(answer.status === 204 ? undefined : (answer.text ?? JSON.stringify(answer.body ?? {})));
        return;
      }
      const ext = path.extname(url.pathname);
      if (ext && TYPES[ext]) {
        const file = path.join(dist, path.normalize(url.pathname));
        if (!file.startsWith(dist)) {
          res.writeHead(404).end();
          return;
        }
        try {
          const content = await readFile(file);
          res.writeHead(200, { 'Content-Type': TYPES[ext] }).end(content);
        } catch {
          res.writeHead(404).end();
        }
        return;
      }
      // Any other path is a screen of the single-page application: index.html with a fresh nonce.
      const nonce = randomBytes(16).toString('base64');
      res.writeHead(200, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store',
        'Content-Security-Policy': csp(nonce),
      });
      res.end(indexTemplate.replace('__CSP_NONCE__', nonce));
    })();
  });

  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address() as AddressInfo;
  return {
    url: `http://127.0.0.1:${port}`,
    core,
    dropStreams: () => {
      for (const res of open) res.destroy();
      open.clear();
    },
    close: async () => {
      for (const res of open) res.end();
      server.closeAllConnections();
      await new Promise<void>((resolve) => server.close(() => resolve()));
    },
  };
}
