// Minimal static file server for the built Storybook (visual tests only). Binds to 127.0.0.1.
// Path handling is boundary-checked with path.relative() on real (symlink-resolved) paths, so encoded
// traversal and sibling directories that share the root's name prefix are refused.
import { createReadStream } from "node:fs";
import { realpath, stat } from "node:fs/promises";
import { createServer } from "node:http";
import { extname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";

const TYPES = {
  ".html": "text/html; charset=utf-8",
  ".js": "text/javascript",
  ".mjs": "text/javascript",
  ".css": "text/css",
  ".json": "application/json",
  ".svg": "image/svg+xml",
  ".woff2": "font/woff2",
  ".png": "image/png",
  ".ico": "image/x-icon",
};

/** True when `candidate` is `root` itself or strictly inside it. */
export function isInside(root, candidate) {
  const rel = relative(root, candidate);
  return rel === "" || (!rel.startsWith(`..${sep}`) && rel !== ".." && !isAbsolute(rel));
}

/**
 * Maps a request URL to a file under `root`.
 * Returns { status: 200, file } | { status: 400 | 403 | 404 }.
 */
export async function resolveRequest(root, requestUrl) {
  const realRoot = await realpath(root);
  let pathname;
  try {
    pathname = decodeURIComponent(new URL(requestUrl ?? "/", "http://127.0.0.1").pathname);
  } catch {
    return { status: 400 }; // malformed percent-encoding
  }
  if (pathname.includes("\0")) return { status: 400 };

  let file = resolve(realRoot, `.${pathname.startsWith("/") ? pathname : `/${pathname}`}`);
  if (!isInside(realRoot, file)) return { status: 403 };
  try {
    file = await realpath(file); // a symlink must not lead outside the root either
    if (!isInside(realRoot, file)) return { status: 403 };
    if ((await stat(file)).isDirectory()) {
      // The directory index is resolved and boundary-checked too: an index.html symlink must not escape.
      file = await realpath(join(file, "index.html"));
      if (!isInside(realRoot, file)) return { status: 403 };
      if (!(await stat(file)).isFile()) return { status: 404 };
    }
  } catch {
    return { status: 404 };
  }
  return { status: 200, file };
}

export function createStaticServer(root) {
  return createServer(async (req, res) => {
    if (req.method !== "GET" && req.method !== "HEAD") {
      res.writeHead(405).end();
      return;
    }
    const result = await resolveRequest(root, req.url);
    if (result.status !== 200) {
      res.writeHead(result.status).end();
      return;
    }
    res.writeHead(200, { "content-type": TYPES[extname(result.file)] ?? "application/octet-stream", "x-content-type-options": "nosniff" });
    if (req.method === "HEAD") {
      res.end();
      return;
    }
    createReadStream(result.file).pipe(res);
  });
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = resolve(process.argv[2] ?? "storybook-static");
  const port = Number(process.argv[3] ?? 6106);
  createStaticServer(root).listen(port, "127.0.0.1");
}
