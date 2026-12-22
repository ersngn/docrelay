import test from "node:test";
import assert from "node:assert/strict";
import { inspectDocker } from "../src/docker.mjs";
import { fakeRun, fail, reply, volumeListed, VOLUME, CREATED } from "./helpers.mjs";

const statuses = (d) => Object.fromEntries(d.results.map((r) => [r.label, r.status]));
const CONFIG = "/work/a/infra/docker/compose.yaml";
const inspect = (overrides, env = {}) => { const f = fakeRun(overrides); return inspectDocker({ env, run: f.run, root: "/work/a" }).then((d) => ({ ...d, calls: f.calls })); };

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

test("own resources are recognised; foreign resources with our names conflict", async () => {
  const own = await inspect({ ...volumeListed, "docker ps": reply(`docrelay-dev-postgres-1\tdocrelay-dev\t${CONFIG}\t127.0.0.1:55470->5432/tcp\n`) });
  assert.equal(statuses(own)["Docker resources"], "PASS");
  assert.deepEqual(own.volume, { state: "present", createdAt: CREATED });
  assert.deepEqual(own.publishers.get(55470), { name: "docrelay-dev-postgres-1", own: true });

  for (const foreign of [
    { "docker volume ls": reply(`${VOLUME}\t\n`) },
    { "docker network ls": reply("docrelay-dev_default\tsomething\n") },
    { "docker ps": reply("docrelay-dev-postgres-1\t\t\t\n") },
  ]) assert.equal(statuses(await inspect(foreign))["Docker resources"], "FAIL");

  const other = await inspect({ "docker ps": reply("docrelay-dev-postgres-1\tdocrelay-dev\t/work/b/infra/docker/compose.yaml\t\n") });
  assert.equal(statuses(other)["Docker resources"], "WARN");
  assert.ok(!JSON.stringify(other.results).includes("/work/b"));

  const files = async (value) => statuses(await inspect({ "docker ps": reply(`docrelay-dev-postgres-1\tdocrelay-dev\t${value}\t\n`) }))["Docker resources"];
  assert.equal(await files(`${CONFIG},/work/a/override.yaml`), "PASS");
  assert.equal(await files(`${CONFIG},/work/b/override.yaml`), "WARN");
  assert.equal(await files("/work/a-second/compose.yaml"), "WARN");
});

test("an own container reachable from the network fails; loopback is fine", async () => {
  const ports = (p) => inspect({ "docker ps": reply(`docrelay-dev-postgres-1\tdocrelay-dev\t${CONFIG}\t${p}\n`) }).then((d) => statuses(d)["Docker resources"]);
  for (const p of ["0.0.0.0:55470->5432/tcp", "127.0.0.1:55470->5432/tcp, [::]:55470->5432/tcp", ":::55470->5432/tcp", "192.0.2.4:1-3->1-3/tcp"]) assert.equal(await ports(p), "FAIL", p);
  for (const p of ["127.0.0.1:55470->5432/tcp", "[::1]:55470->5432/tcp", "5432/tcp", ""]) assert.equal(await ports(p), "PASS", p);
});

test("a conflicting volume is never proposed for removal", async () => {
  const d = await inspect({ "docker volume ls": reply(`${VOLUME}\t\n`) });
  const { fix } = d.results.find((r) => r.status === "FAIL");
  assert.match(fix, /Do not delete/);
  assert.doesNotMatch(fix, /remov|rename/i);
});

test("other projects, including docrelay-local, are not conflicts", async () => {
  const d = await inspect({
    "docker ps": reply(`docrelay-local-postgres-1\tdocrelay-local\t${CONFIG}\t127.0.0.1:5432->5432/tcp\n`),
    "docker volume ls": reply("docrelay-local_postgres-data\tdocrelay-local\n"),
  });
  assert.equal(statuses(d)["Docker resources"], "PASS");
  assert.equal(d.volume.state, "absent");
});

test("an unreadable resource list is never treated as absent", async () => {
  const d = await inspect({ "docker volume ls": fail() });
  assert.equal(statuses(d)["Docker resources"], "FAIL");
  assert.equal(d.volume.state, "unknown");
  const e = await inspect({ ...volumeListed, "docker volume inspect": fail() });
  assert.deepEqual(e.volume, { state: "present" }); // known to exist, although it could not be described
  assert.equal(statuses(e)["Docker resources"], "FAIL");
  assert.equal(statuses(await inspect({ ...volumeListed, "docker volume inspect": reply("\n") }))["Docker resources"], "FAIL");
});
