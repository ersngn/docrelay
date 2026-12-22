// The HTTPS edge of the development Portal: terminates TLS with .NET's development certificate and forwards to the internal port.
// Overwrites every forwarding header (ADR-014) and adds the run's edge key. Forwards only while the supervisor has recently proven that
// the internal port refuses everybody else. Writes no file and logs no request.
import http from "node:http";
import https from "node:https";
import { readFileSync } from "node:fs";
import { X509Certificate } from "node:crypto";
import tls from "node:tls";
import { GUARD_HEADER } from "./settings.mjs";

const HOP_BY_HOP = new Set(["connection", "keep-alive", "proxy-connection", "proxy-authenticate", "proxy-authorization", "te", "trailer", "transfer-encoding", "upgrade"]);
const pairs = (raw) => Array.from({ length: raw.length / 2 }, (_, i) => [raw[2 * i], raw[2 * i + 1]]);
const tokens = (list) => new Set(list.filter(([name]) => name.toLowerCase() === "connection").flatMap(([, value]) => value.toLowerCase().split(",").map((t) => t.trim())));

/** Client headers that may travel on, by lower-case name; everything about the connection or the forwarding path is dropped. */
function forwardedHeaders(request, { authority, key }) {
  const list = pairs(request.rawHeaders), named = tokens(list), headers = Object.create(null);
  for (const [name, value] of list) {
    const lower = name.toLowerCase();
    if (lower === "content-length") { headers[lower] = value; continue; } // framing: a Connection header cannot remove it
    if (HOP_BY_HOP.has(lower) || named.has(lower) || lower === "forwarded" || lower.startsWith("x-forwarded-") || lower === "x-real-ip" || lower === GUARD_HEADER) continue;
    if (lower === "cookie") headers.cookie = headers.cookie ? `${headers.cookie}; ${value}` : value;
    else headers[lower] = lower in headers ? [headers[lower], value].flat() : value;
  }
  if (request.headers["transfer-encoding"] !== undefined) headers["transfer-encoding"] = "chunked"; // for every method, not only POST
  return { ...headers, host: authority, "x-forwarded-for": request.socket.remoteAddress?.replace(/^::ffff:/, "") ?? "127.0.0.1", "x-forwarded-proto": "https",
    "x-forwarded-host": authority, [GUARD_HEADER]: key };
}

/** Flat header list for the client. HSTS would force HTTPS on every other localhost port, so it never passes. */
function responseHeaders(raw, keep = []) {
  const list = pairs(raw), named = tokens(list);
  return list.filter(([name]) => { const lower = name.toLowerCase(); return keep.includes(lower) || !(HOP_BY_HOP.has(lower) || named.has(lower) || lower === "strict-transport-security" || lower === GUARD_HEADER); });
}

const refusal = (request, authority) => {
  if (!request.url.startsWith("/")) return 400; // no absolute targets
  const hosts = pairs(request.rawHeaders).filter(([name]) => name.toLowerCase() === "host");
  if (hosts.length !== 1) return 400;
  return hosts[0][1] === authority ? 0 : 421;
};
const plain = (response, status, text) => { response.writeHead(status, { "content-type": "text/plain; charset=utf-8", "cache-control": "no-store", connection: "close" }); response.end(`${text}\n`); };

/** @param allowed whether forwarding is allowed right now; asked for every request and, for open channels, twice a second */
export function createEdge({ identity, key, port, upstreamPort, allowed = () => true, idle = 300_000 }) {
  const authority = `localhost:${port}`, origin = `https://${authority}`;
  const upstream = (request) => ({ host: "127.0.0.1", port: upstreamPort, method: request.method, path: request.url, headers: forwardedHeaders(request, { authority, key }), agent: false });

  const onRequest = (request, response) => {
    const status = refusal(request, authority);
    if (status) return plain(response, status, `Open ${origin}`);
    if (!allowed()) { response.setHeader("retry-after", "1"); return plain(response, 503, "The Portal is being checked. Try again in a moment."); }
    let outgoing;
    try { outgoing = http.request(upstream(request)); } catch { return plain(response, 400, "Bad request"); } // for example a target Node.js refuses to send
    outgoing.setTimeout(idle, () => outgoing.destroy(new Error("idle")));
    outgoing.on("response", (incoming) => {
      response.writeHead(incoming.statusCode, incoming.statusMessage, responseHeaders(incoming.rawHeaders).flat());
      incoming.on("error", () => response.destroy());
      incoming.on("aborted", () => response.destroy());
      incoming.pipe(response);
    });
    outgoing.on("error", () => { if (response.headersSent) response.destroy(); else plain(response, 502, "The Portal does not answer yet. Try again in a moment."); });
    response.on("close", () => outgoing.destroy());
    request.on("error", () => outgoing.destroy());
    if (request.headers["content-length"] !== undefined || request.headers["transfer-encoding"] !== undefined) request.pipe(outgoing);
    else outgoing.end();
    return undefined;
  };

  const channels = new Set(); // open WebSockets; closed when forwarding is suspended
  setInterval(() => { if (channels.size > 0 && !allowed()) for (const socket of channels) socket.destroy(); }, 500).unref();
  const onUpgrade = (request, socket, head) => {
    const refuse = (status, text) => socket.end(`HTTP/1.1 ${status} ${text}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n`);
    socket.on("error", () => socket.destroy());
    const status = refusal(request, authority);
    if (status) return refuse(status, status === 421 ? "Misdirected Request" : "Bad Request");
    // Only Next.js's own development channel uses WebSockets.
    if (!request.url.startsWith("/_next/") || request.headers.origin !== origin || request.headers.upgrade?.toLowerCase() !== "websocket") return refuse(403, "Forbidden");
    if (!allowed()) return refuse(503, "Service Unavailable");
    let outgoing;
    try { const options = upstream(request); outgoing = http.request({ ...options, headers: { ...options.headers, connection: "Upgrade", upgrade: "websocket" } }); } catch { return refuse(400, "Bad Request"); }
    outgoing.setTimeout(30_000, () => outgoing.destroy(new Error("idle")));
    outgoing.on("upgrade", (incoming, tunnel, first) => {
      tunnel.setTimeout(0);
      const lines = responseHeaders(incoming.rawHeaders, ["connection", "upgrade"]).map(([name, value]) => `${name}: ${value}\r\n`).join("");
      socket.write(`HTTP/1.1 101 Switching Protocols\r\n${lines}\r\n`);
      if (first.length > 0) socket.write(first);
      if (head.length > 0) tunnel.write(head);
      channels.add(socket);
      socket.on("close", () => channels.delete(socket));
      for (const [a, b] of [[socket, tunnel], [tunnel, socket]]) { a.on("error", () => b.destroy()); a.on("close", () => b.destroy()); a.pipe(b); }
    });
    outgoing.on("response", (incoming) => { incoming.resume(); refuse(502, "Bad Gateway"); });
    outgoing.on("error", () => refuse(502, "Bad Gateway"));
    socket.on("close", () => outgoing.destroy());
    outgoing.end();
    return undefined;
  };

  return ["127.0.0.1", "::1"].map((host) => {
    const server = https.createServer({ ...identity, minVersion: "TLSv1.2" }, onRequest);
    server.headersTimeout = 30_000;
    server.requestTimeout = idle;
    server.on("upgrade", onUpgrade);
    server.on("tlsClientError", (_, socket) => socket.destroy()); // for example plain HTTP: no page, no redirect
    server.on("clientError", (_, socket) => socket.destroy());
    return { host, server };
  });
}

/** Loads .NET's PFX and proves that it is the certificate that was checked for trust. Errors never carry the content. */
export function loadCertificate(path, fingerprint) {
  let pfx, leaf;
  try {
    pfx = readFileSync(path);
    leaf = new X509Certificate(tls.createSecureContext({ pfx }).context.getCertificate());
  } catch { throw new Error("The development certificate's file cannot be used."); }
  if (leaf.fingerprint.replaceAll(":", "") !== fingerprint) throw new Error("The development certificate's file holds another certificate.");
  return pfx;
}

if (process.argv[1] === import.meta.filename) {
  const { port, upstreamPort, certificate, fingerprint, keyFile, leaseFile } = JSON.parse(process.argv[2]);
  const servers = createEdge({ identity: { pfx: loadCertificate(certificate, fingerprint) }, key: readFileSync(keyFile, "utf8"), port, upstreamPort,
    // The time until which forwarding is allowed. A missing, unreadable or old value means no: also when the supervisor hangs or is gone.
    allowed: () => { try { return Number(readFileSync(leaseFile, "utf8")) > Date.now(); } catch { return false; } } });
  for (const { host, server } of servers) {
    server.on("error", (error) => {
      if (host === "::1" && ["EADDRNOTAVAIL", "EAFNOSUPPORT"].includes(error.code)) return; // no IPv6 on this computer
      console.error(`The edge cannot listen (${error.code}).`);
      process.exit(1);
    });
    server.listen({ port, host, ipv6Only: host === "::1" });
  }
  process.on("SIGTERM", () => { for (const { server } of servers) { server.close(); server.closeAllConnections(); } setTimeout(() => process.exit(0), 200); });
}
