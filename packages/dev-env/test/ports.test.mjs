import test from "node:test";
import assert from "node:assert/strict";
import net from "node:net";
import { checkPorts, probePort } from "../src/ports.mjs";
import { DEFAULT, reservedPorts } from "../src/settings.mjs";
import { fakeRun, reply } from "./helpers.mjs";

const none = new Map();
const busy = (...ports) => async (port) => (ports.includes(port) ? "busy" : "free");

test("the reserved ports are the owner-approved ones", () => {
  assert.deepEqual(reservedPorts(DEFAULT).map((p) => p.port), [3443, 3444, 3401, 5480, 55470, 11470, 18470]);
});

test("all free", async () => {
  const results = await checkPorts({ probe: busy(), publishers: none, run: fakeRun().run });
  assert.deepEqual(results.map((r) => r.status), ["PASS"]);
});

test("a conflict names the port, the service and the process, and nothing else about it", async () => {
  const f = fakeRun({ "lsof": reply("p4242\ncnode\n") });
  const results = await checkPorts({ probe: busy(3443), publishers: none, run: f.run });
  const conflict = results.find((r) => r.status === "FAIL");
  assert.match(conflict.detail, /3443.*Portal.*node.*4242/);
  assert.match(conflict.fix, /yourself/);
});

test("own containers may hold the ports; a foreign container is named", async () => {
  const publishers = new Map([[55470, { name: "docrelay-dev-postgres-1", own: true }], [18470, { name: "other-mail", own: false }]]);
  const results = await checkPorts({ probe: busy(55470, 18470), publishers, run: fakeRun().run });
  assert.deepEqual(results.filter((r) => r.status === "FAIL").map((r) => /18470.*other-mail/.test(r.detail)), [true]);
});

test("probing a real listener finds it, leaves it running, and leaves a free port free", async (t) => {
  for (const host of ["127.0.0.1", "0.0.0.0"]) {
    const server = net.createServer((s) => s.end());
    t.after(() => server.close()); // also after a failed assertion; otherwise the test process never exits
    await new Promise((r) => server.listen(0, host, r));
    const { port } = server.address();
    assert.equal(await probePort(port, ["127.0.0.1"]), "busy", host);
    assert.equal(server.listening, true);
    await new Promise((r) => server.close(r));
    assert.equal(await probePort(port, ["127.0.0.1"]), "free", host);
    assert.equal(await probePort(port, ["127.0.0.1"]), "free", host);
  }
});

test("an IPv6-only listener blocks a localhost service", async (t) => {
  const server = net.createServer((s) => s.end());
  t.after(() => server.close());
  const listening = await new Promise((r) => { server.once("error", () => r(false)); server.listen({ port: 0, host: "::1", ipv6Only: true }, () => r(true)); });
  if (!listening) return t.skip("no IPv6 loopback on this machine");
  const { port } = server.address();
  assert.equal(await probePort(port, ["127.0.0.1", "::1"]), "busy");
  await new Promise((r) => server.close(r));
});
