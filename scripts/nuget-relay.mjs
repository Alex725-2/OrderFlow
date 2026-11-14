// Optional Windows workaround for a restricted Schannel credential store.
// Forwards read-only package downloads to the official NuGet flat container.
// Run manually; never needed by Docker or CI. Bound to loopback only.
import http from 'node:http';
const port = 8791;
http.createServer(async (req, res) => {
  if (req.method !== 'GET') { res.writeHead(405).end(); return; }
  if (req.url === '/index.json') {
    res.setHeader('Content-Type', 'application/json');
    res.end(JSON.stringify({ version: '3.0.0', resources: [{ '@id': `http://127.0.0.1:${port}/flat/`, '@type': 'PackageBaseAddress/3.0.0' }] })); return;
  }
  if (!/^\/flat\/[a-z0-9./_-]+$/.test(req.url ?? '')) { res.writeHead(404).end(); return; }
  try {
    const upstream = await fetch(`https://api.nuget.org/v3-flatcontainer/${req.url.slice(6)}`, { signal: AbortSignal.timeout(60000) });
    res.writeHead(upstream.status, { 'Content-Type': upstream.headers.get('content-type') ?? 'application/octet-stream' });
    res.end(Buffer.from(await upstream.arrayBuffer()));
  } catch { res.writeHead(502).end('NuGet upstream unavailable'); }
}).listen(port, '127.0.0.1', () => console.log(`Official NuGet read-only relay: http://127.0.0.1:${port}/index.json`));
