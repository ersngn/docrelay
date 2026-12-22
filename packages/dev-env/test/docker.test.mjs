import test from "node:test";
import assert from "node:assert/strict";
import { inspectDocker } from "../src/docker.mjs";
import { fakeRun, fail, ID, reply, volumeListed, VOLUME } from "./helpers.mjs";

const statuses = (d) => Object.fromEntries(d.results.map((r) => [r.label, r.status]));
const inspect = (overrides, env = {}) => { const f = fakeRun(overrides); return inspectDocker({ env, run: f.run }).then((d) => ({ ...d, calls: f.calls })); };

test("healthy local engine without DocRelay resources", async () => {
  const d = await inspect();
  assert.deepEqual(statuses(d), { "Docker context": "PASS", "Docker Engine": "PASS", "Docker Compose": "PASS", "Docker resources": "PASS" });
  assert.deepEqual(d.volume, { state: "absent" });
});

test("a remote endpoint fails before any engine is contacted, and is never printed", async () => {
  for (const endpoint of ["tcp://db.example.test:2376", "ssh://admin@host.example.test", "tcp://127.0.0.1:2375", "https://x", "unix://"]) {
    const d = await inspect({ "docker context inspect": reply(`${JSON.stringify(endpoint)}\n`) });
    assert.equal(statuses(d)["Docker context"], "FAIL", endpoint);
    assert.deepEqual(d.calls.map((c) => c.args.slice(0, 2).join(" ")), ["context inspect"]);
    assert.ok(!JSON.stringify(d.results).includes("example.test"));
    assert.deepEqual(d.volume, { state: "unknown" });
  }
});

test("engine calls are pinned to the endpoint that was checked", async () => {
  const d = await inspect({}, { DOCKER_CONTEXT: "other" });
  assert.equal(d.calls[0].env.DOCKER_CONTEXT, "other");
  for (const call of d.calls.slice(1)) {
    assert.equal(call.env.DOCKER_HOST, "unix:///var/run/docker.sock");
    assert.equal(call.env.DOCKER_CONTEXT, undefined);
  }
});

test("CLI missing, engine stopped, engine hanging, Compose missing or v1", async () => {
  assert.equal(statuses(await inspect({ "docker context inspect": fail("missing", null) }))["Docker context"], "FAIL");
  for (const reason of ["failed", "timeout"]) {
    const d = await inspect({ "docker version": fail(reason) });
    assert.equal(statuses(d)["Docker Engine"], "FAIL");
    assert.equal(d.volume.state, "unknown");
    assert.ok(!d.calls.some((c) => ["ps", "volume", "network"].includes(c.args[0])));
  }
  assert.equal(statuses(await inspect({ "docker compose version": fail() }))["Docker Compose"], "FAIL");
  assert.equal(statuses(await inspect({ "docker compose version": reply("1.29.2\n") }))["Docker Compose"], "FAIL");
});

const container = (name, { project = "docrelay-dev", label = ID, ports = "", status = "Up 5 seconds (healthy)" } = {}) => `${name}\t${project}\t${label}\t${ports}\t${status}\n`;

test("own resources are recognised by their label; foreign resources with our names conflict", async () => {
  const own = await inspect({ ...volumeListed, "docker ps": reply(container("docrelay-dev-postgres-1", { ports: "127.0.0.1:55470->5432/tcp" }) + container("docrelay-dev-mailpit-1", { status: "Exited (0) 1 hour ago" })) });
  assert.equal(statuses(own)["Docker resources"], "PASS");
  assert.deepEqual(own.volume, { state: "present", instanceId: ID });
  assert.deepEqual(own.publishers.get(55470), { name: "docrelay-dev-postgres-1", own: true });
  assert.deepEqual([...own.services.values()].map((c) => [c.running, c.healthy]), [[true, true], [false, false]]);
  assert.equal(own.endpoint, "unix:///var/run/docker.sock");

  for (const foreign of [
    { "docker volume ls": reply(`${VOLUME}\t\n`) },
    { "docker network ls": reply("docrelay-dev_default\tsomething\n") },
    { "docker ps": reply(container("docrelay-dev-postgres-1", { project: "", label: "" })) },
    { "docker ps": reply(container("docrelay-dev-postgres-1", { label: "" })) }, // started by hand from the Compose files
    { "docker ps": reply(container("docrelay-dev-other-1")) },
  ]) {
    const d = await inspect(foreign);
    assert.equal(statuses(d)["Docker resources"], "FAIL");
    assert.equal(d.services.size, 0);
  }
});

test("other projects, including docrelay-local, are not conflicts", async () => {
  const d = await inspect({
    "docker ps": reply(container("docrelay-local-postgres-1", { project: "docrelay-local", label: "", ports: "127.0.0.1:5432->5432/tcp" })),
    "docker volume ls": reply("docrelay-local_postgres-data\t\n"),
  });
  assert.equal(statuses(d)["Docker resources"], "PASS");
  assert.equal(d.volume.state, "absent");
});

test("an own container reachable from the network fails; loopback is fine", async () => {
  const ports = (p) => inspect({ "docker ps": reply(container("docrelay-dev-postgres-1", { ports: p })) }).then((d) => statuses(d)["Docker resources"]);
  for (const p of ["0.0.0.0:55470->5432/tcp", "127.0.0.1:55470->5432/tcp, [::]:55470->5432/tcp", ":::55470->5432/tcp", "192.0.2.4:1-3->1-3/tcp"]) assert.equal(await ports(p), "FAIL", p);
  for (const p of ["127.0.0.1:55470->5432/tcp", "[::1]:55470->5432/tcp", "5432/tcp", ""]) assert.equal(await ports(p), "PASS", p);
});

test("a conflicting volume is never proposed for removal", async () => {
  const d = await inspect({ "docker volume ls": reply(`${VOLUME}\t\n`) });
  const { fix } = d.results.find((r) => r.status === "FAIL");
  assert.match(fix, /Do not delete/);
  assert.doesNotMatch(fix, /remov|rename/i);
});

test("S8: an unreadable resource list is never treated as absent", async () => {
  for (const list of ["docker volume ls", "docker ps", "docker network ls"]) {
    const d = await inspect({ [list]: fail() });
    assert.equal(statuses(d)["Docker resources"], "FAIL");
    assert.equal(d.volume.state, "unknown");
  }
});
