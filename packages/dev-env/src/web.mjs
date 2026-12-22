// Small HTTP clients for the readiness checks. TLS trusts exactly the development certificate that was checked.
import http from "node:http";
import https from "node:https";
import net from "node:net";
import tls from "node:tls";
import { randomBytes, X509Certificate } from "node:crypto";

function request(client, options, { method = "GET", headers = {}, body, timeout = 5_000 } = {}) {
  return new Promise((resolve, reject) => {
    const outgoing = client.request({ ...options, method, headers: { ...headers, ...(body === undefined ? {} : { "content-length": Buffer.byteLength(body) }) }, agent: false }, (response) => {
      let text = "";
      response.setEncoding("utf8").on("data", (chunk) => { if (text.length < 4 << 20) text += chunk; });
      response.on("end", () => resolve({ status: response.statusCode, headers: response.headers, text })).on("error", reject);
    });
    const timer = setTimeout(() => outgoing.destroy(Object.assign(new Error("timeout"), { code: "TIMEOUT" })), timeout);
    outgoing.on("error", reject).on("close", () => clearTimeout(timer));
    outgoing.end(body);
  });
}

export const plainRequest = (port, path, options) => request(http, { host: "127.0.0.1", port, path }, options);

/** The certificate the edge presents, if it is the expected one; it then serves as the only authority. */
export function edgeAuthority(port, fingerprint) {
  return new Promise((resolve, reject) => {
    const socket = tls.connect({ host: "127.0.0.1", port, servername: "localhost", rejectUnauthorized: false }, () => {
      const raw = socket.getPeerCertificate(true).raw;
      socket.destroy();
      const certificate = new X509Certificate(raw);
      if (certificate.fingerprint.replaceAll(":", "") === fingerprint) resolve(certificate.toString());
      else reject(new Error("unexpected certificate"));
    });
    socket.setTimeout(5_000, () => socket.destroy(new Error("timeout")));
    socket.once("error", reject);
  });
}

export const edgeRequest = (port, authority, path, options = {}) => request(https, { host: "127.0.0.1", port, path, servername: "localhost", ca: authority },
  { ...options, headers: { host: `localhost:${port}`, ...options.headers } });

/** Status line of a WebSocket upgrade: "101", another status, or "closed" without an answer. */
export function upgrade({ port, authority, host, origin, path, headers = "", timeout = 5_000 }) {
  return new Promise((resolve) => {
    const socket = authority ? tls.connect({ host: "127.0.0.1", port, servername: "localhost", ca: authority }) : net.connect({ host: "127.0.0.1", port });
    const finish = (value) => { clearTimeout(timer); socket.destroy(); resolve(value); };
    const timer = setTimeout(() => finish("timeout"), timeout);
    socket.once(authority ? "secureConnect" : "connect", () => socket.write(`GET ${path} HTTP/1.1\r\nHost: ${host}\r\nOrigin: ${origin}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n`
      + `Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: ${randomBytes(16).toString("base64")}\r\n${headers}\r\n`));
    socket.once("data", (chunk) => finish(/^HTTP\/1\.1 (\d{3})/.exec(String(chunk))?.[1] ?? "invalid"));
    socket.once("close", () => finish("closed")).on("error", (error) => { if (error.code === "ECONNREFUSED") finish("refused"); });
  });
}
