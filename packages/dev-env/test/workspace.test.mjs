import test from "node:test";
import assert from "node:assert/strict";
import { rmSync } from "node:fs";
import { join } from "node:path";
import { checkConfiguration, checkDependencies } from "../src/workspace.mjs";
import { checkout, write, SECRET } from "./helpers.mjs";

test("dependencies: installed, stale, missing", (t) => {
  const root = checkout(t);
  assert.equal(checkDependencies(root).status, "PASS");
  write(root, "pnpm-lock.yaml", "lock-b\n");
  assert.equal(checkDependencies(root).status, "WARN");
  rmSync(join(root, "apps/portal/node_modules"), { recursive: true });
  const r = checkDependencies(root);
  assert.equal(r.status, "FAIL");
  assert.match(r.detail, /portal/);
  assert.match(r.fix, /pnpm install --frozen-lockfile/);
});

test("configuration: required files", (t) => {
  const root = checkout(t);
  assert.deepEqual(checkConfiguration(root, {}).map((r) => r.status), ["PASS"]);
  rmSync(join(root, "src/Hosts/DocRelay.Worker/DocRelay.Worker.csproj"));
  const r = checkConfiguration(root, {}).find((x) => x.status === "FAIL");
  assert.match(r.detail, /DocRelay\.Worker\.csproj/);
});

test("variables that open other addresses are recognised", (t) => {
  const root = checkout(t);
  for (const name of ["Automation__EmailDelivery__Enabled", "Kestrel__Endpoints__x__Url", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "DOTNET_HTTP_PORTS", "DOTNET_URLS", "ASPNETCORE_Kestrel__Endpoints__x__Url", "URLS"]) {
    assert.match(JSON.stringify(checkConfiguration(root, { [name]: "x" })), new RegExp(name), name);
  }
});

test("overriding variables and env files are reported by name only", (t) => {
  const root = checkout(t);
  write(root, "apps/portal/.env.local", `X=${SECRET}`);
  write(root, "apps/portal/.env.example", "X=");
  const results = checkConfiguration(root, { ConnectionStrings__DocRelayRuntime: `Password=${SECRET}`, NODE_TLS_REJECT_UNAUTHORIZED: "0", Admission__Pools__x: "1", PATH: "/bin" });
  const text = JSON.stringify(results);
  assert.deepEqual(results.map((r) => r.status), ["PASS", "WARN", "WARN"]);
  assert.match(text, /ConnectionStrings__DocRelayRuntime/);
  assert.match(text, /Admission__Pools__x/);
  assert.match(text, /NODE_TLS_REJECT_UNAUTHORIZED/);
  assert.match(text, /apps\/portal\/\.env\.local/);
  assert.ok(!text.includes(SECRET) && !text.includes(".env.example"));
});
