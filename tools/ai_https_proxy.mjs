import { createServer } from "node:http";
import { Readable } from "node:stream";

const host = "127.0.0.1";
const port = Number(process.env.AI_HTTPS_PROXY_PORT || 8788);

const hopByHopHeaders = new Set([
  "connection",
  "keep-alive",
  "proxy-authenticate",
  "proxy-authorization",
  "te",
  "trailer",
  "transfer-encoding",
  "upgrade",
  "host",
  "content-length",
]);

function proxyTarget(req) {
  const url = new URL(req.url || "/", `http://${host}:${port}`);
  const match = url.pathname.match(/^\/https\/([^/]+)(\/.*)?$/);
  if (!match) return null;
  const remoteHost = decodeURIComponent(match[1]);
  const remotePath = match[2] || "/";
  return `https://${remoteHost}${remotePath}${url.search}`;
}

function copyRequestHeaders(headers) {
  const out = {};
  for (const [key, value] of Object.entries(headers)) {
    if (!hopByHopHeaders.has(key.toLowerCase()) && value !== undefined) {
      out[key] = value;
    }
  }
  return out;
}

function copyResponseHeaders(headers) {
  const out = {};
  headers.forEach((value, key) => {
    if (!hopByHopHeaders.has(key.toLowerCase())) out[key] = value;
  });
  return out;
}

const server = createServer(async (req, res) => {
  if (req.url === "/health") {
    res.writeHead(200, { "content-type": "text/plain; charset=utf-8" });
    res.end("ok");
    return;
  }

  const target = proxyTarget(req);
  if (!target) {
    res.writeHead(404, { "content-type": "text/plain; charset=utf-8" });
    res.end("Use /https/<host>/<path>.");
    return;
  }

  try {
    const method = req.method || "GET";
    const hasBody = !["GET", "HEAD"].includes(method.toUpperCase());
    const upstream = await fetch(target, {
      method,
      headers: copyRequestHeaders(req.headers),
      body: hasBody ? req : undefined,
      duplex: hasBody ? "half" : undefined,
    });

    res.writeHead(upstream.status, upstream.statusText, copyResponseHeaders(upstream.headers));
    if (upstream.body) {
      Readable.fromWeb(upstream.body).pipe(res);
    } else {
      res.end();
    }
  } catch (err) {
    res.writeHead(502, { "content-type": "application/json; charset=utf-8" });
    res.end(JSON.stringify({ error: String(err?.message || err) }));
  }
});

server.on("error", (err) => {
  if (err?.code === "EADDRINUSE") {
    console.log(`AI HTTPS proxy already running on http://${host}:${port}`);
    process.exitCode = 0;
    return;
  }
  console.error(err);
  process.exitCode = 1;
});

server.listen(port, host, () => {
  console.log(`AI HTTPS proxy listening on http://${host}:${port}`);
});
