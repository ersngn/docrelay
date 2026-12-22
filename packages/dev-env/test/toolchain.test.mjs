import test from "node:test";
import assert from "node:assert/strict";
import { checkNode, checkPnpm, checkDotnet, sdkMatches } from "../src/toolchain.mjs";
import { readRequirements } from "../src/requirements.mjs";
import { checkout, fakeRun, fail, reply, write } from "./helpers.mjs";

test("requirements come from the canonical repository files", (t) => {
  const root = checkout(t);
  assert.deepEqual(readRequirements(root), {
    node: "26.13.1", nodeMajor: 26, pnpm: "9.15.9",
    sdk: { version: "10.0.405", rollForward: "latestPatch", allowPrerelease: false },
  });
  write(root, "global.json", "{");
  assert.throws(() => readRequirements(root), /global\.json/);
});

test("Node.js: minimum, older, and a different major", (t) => {
  const req = readRequirements(checkout(t));
  assert.equal(checkNode(req, "26.13.1").status, "PASS");
  assert.equal(checkNode(req, "26.14.0").status, "PASS");
  assert.equal(checkNode(req, "26.13.0").status, "FAIL");
  assert.equal(checkNode(req, "22.20.0").status, "FAIL");
  assert.equal(checkNode(req, "27.0.0").status, "WARN");
});

test("pnpm: the running version comes from the user agent, otherwise from a network-free call", async (t) => {
  const req = readRequirements(checkout(t));
  const quiet = fakeRun();
  assert.equal((await checkPnpm(req, { npm_config_user_agent: "pnpm/9.15.9 npm/? node/v26.13.1" }, quiet.run)).status, "PASS");
  assert.equal(quiet.calls.length, 0);
  assert.equal((await checkPnpm(req, { npm_config_user_agent: "pnpm/10.1.0 npm/?" }, quiet.run)).status, "FAIL");
  const direct = fakeRun();
  assert.equal((await checkPnpm(req, {}, direct.run, "/repo")).status, "PASS");
  // Corepack and pnpm must not download another version as a side effect.
  assert.equal(direct.calls[0].cwd, "/repo"); // a Corepack shim answers with another version elsewhere
  assert.equal(direct.calls[0].env.COREPACK_ENABLE_NETWORK, "0");
  for (const prefix of ["npm_config_", "pnpm_config_"]) {
    assert.equal(direct.calls[0].env[`${prefix}manage_package_manager_versions`], "false");
    assert.equal(direct.calls[0].env[`${prefix}pm_on_fail`], "ignore");
    assert.equal(direct.calls[0].env[`${prefix}registry`], "http://127.0.0.1:9/");
  }
  assert.equal((await checkPnpm(req, {}, fakeRun({ "pnpm --version": fail("missing", null) }).run)).status, "FAIL");
});

test("SDK roll-forward follows global.json", () => {
  const sdk = (rollForward, allowPrerelease = false) => ({ version: "10.0.405", rollForward, allowPrerelease });
  const cases = [
    ["latestPatch", "10.0.405", true], ["latestPatch", "10.0.412", true], ["latestPatch", "10.0.404", false],
    ["latestPatch", "10.0.500", false], ["latestPatch", "10.1.405", false], ["latestPatch", "10.0.406-preview.1", false],
    ["disable", "10.0.405", true], ["disable", "10.0.406", false],
    ["latestFeature", "10.0.500", true], ["latestFeature", "10.1.100", false],
    ["latestMinor", "10.1.100", true], ["latestMinor", "11.0.100", false], ["latestMajor", "11.0.100", true],
  ];
  for (const [policy, version, expected] of cases) assert.equal(sdkMatches(sdk(policy), version), expected, `${policy} ${version}`);
  assert.equal(sdkMatches(sdk("latestPatch", true), "10.0.406-preview.1"), true);
  assert.equal(sdkMatches(sdk("unknownPolicy"), "10.0.406"), false);
});

test(".NET SDK: compatible, incompatible, missing", async (t) => {
  const req = readRequirements(checkout(t));
  assert.equal((await checkDotnet(req, fakeRun().run)).result.status, "PASS");
  const old = await checkDotnet(req, fakeRun({ "dotnet --list-sdks": reply("10.0.404 [/opt/dotnet/sdk]\n") }).run);
  assert.equal(old.result.status, "FAIL");
  assert.match(old.result.detail, /10\.0\.404/);
  assert.match(old.result.fix, /10\.0\.405/);
  assert.equal((await checkDotnet(req, fakeRun({ "dotnet --list-sdks": fail("missing", null) }).run)).result.status, "FAIL");
});
