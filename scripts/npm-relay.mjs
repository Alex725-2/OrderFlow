// Optional local workaround for Node/npm registry idle timeouts in restricted Windows hosts.
// Fetches only from the official registry. No authentication, no arbitrary upstream URLs.
import http from 'node:http';
const port = 8792;
http.createServer(async (req, res) => {
  if (req.method !== 'GET' || !/^\/[a-zA-Z0-9@%/._~-]+$/.test(req.url ?? '')) { res.writeHead(404).end(); return; }
  try {
    const upstream = await fetch(`https://registry.npmjs.org${req.url}`, { headers: { accept: 'application/vnd.npm.install-v1+json', 'Connection': 'close' }, signal: AbortSignal.timeout(20000) });
    const body = Buffer.from(await upstream.arrayBuffer());
    const json = upstream.headers.get('content-type')?.includes('json');
    const result = json ? Buffer.from(body.toString().replaceAll('https://registry.npmjs.org/', `http://127.0.0.1:${port}/`)) : body;
    res.writeHead(upstream.status, { 'Content-Type': json ? 'application/json' : 'application/octet-stream', 'Content-Length': result.length });
    res.end(result);
  } catch (e) { console.error(req.url, e.message); res.writeHead(502).end('Registry unavailable'); }
}).listen(port, '127.0.0.1', () => console.log(`Official npm read-only relay: http://127.0.0.1:${port}`));
