import { pass, warn, fail } from "./report.mjs";

const VERSION = /^\d+\.\d+\.\d+(-[\w.]+)?$/;
const numbers = (version) => version.split("-")[0].split(".").map(Number);
const compare = (a, b) => { const x = numbers(a), y = numbers(b); return x[0] - y[0] || x[1] - y[1] || x[2] - y[2]; };

export function checkNode(req, version) {
  if (compare(version, req.node) < 0) {
    return fail("Node.js", `${version} is older than the required ${req.node}`, `Switch to Node.js ${req.node} (.nvmrc), for example with "fnm use" or "nvm use".`);
  }
  if (numbers(version)[0] !== req.nodeMajor) {
    return warn("Node.js", `${version} is a different major version than .nvmrc (${req.nodeMajor})`, `Use Node.js ${req.nodeMajor}, the version CI tests.`);
  }
  return pass("Node.js", `${version} (requires ${req.node} or later)`);
}

export async function checkPnpm(req, env, run, root) {
  // When started through pnpm, the user agent names the running version and nothing needs to be started.
  let version = /^pnpm\/(\S+)/.exec(env.npm_config_user_agent ?? "")?.[1];
  if (!version) {
    // In the repository, because a Corepack shim picks the version from packageManager; never allowed to download one.
    // Newer pnpm versions read pnpm_config_* and renamed the setting; the closed registry stops any that ignore both.
    const quiet = { COREPACK_ENABLE_NETWORK: "0", COREPACK_ENABLE_AUTO_PIN: "0" };
    for (const prefix of ["npm_config_", "pnpm_config_"]) {
      Object.assign(quiet, { [`${prefix}manage_package_manager_versions`]: "false", [`${prefix}pm_on_fail`]: "ignore", [`${prefix}registry`]: "http://127.0.0.1:9/" });
    }
    const reply = await run("pnpm", ["--version"], { cwd: root, env: quiet });
    version = reply.stdout.trim();
  }
  const fix = `Install pnpm ${req.pnpm} (packageManager in package.json), for example with "corepack enable".`;
  if (!VERSION.test(version)) return fail("pnpm", `not found or not usable (requires ${req.pnpm})`, fix);
  return version === req.pnpm ? pass("pnpm", version) : fail("pnpm", `${version} instead of the required ${req.pnpm}`, fix);
}

/** Whether global.json accepts an installed SDK version. Unknown policies accept only the exact version. */
export function sdkMatches({ version: wanted, rollForward, allowPrerelease }, version) {
  if (version === wanted) return true;
  if (!VERSION.test(version) || (version.includes("-") && !allowPrerelease) || compare(version, wanted) < 0) return false;
  const [major, minor, patch] = numbers(version), [wMajor, wMinor, wPatch] = numbers(wanted);
  switch (rollForward) {
    case "patch": case "latestPatch":
      return major === wMajor && minor === wMinor && Math.floor(patch / 100) === Math.floor(wPatch / 100);
    case "feature": case "latestFeature": return major === wMajor && minor === wMinor;
    case "minor": case "latestMinor": return major === wMajor;
    case "major": case "latestMajor": return true;
    default: return false;
  }
}

/** Also returns the installed SDKs, best first: the Linux certificate check needs one. */
export async function checkDotnet(req, run) {
  const reply = await run("dotnet", ["--list-sdks"]);
  const sdks = [...reply.stdout.matchAll(/^(\S+) \[(.+)\]$/gm)].map(([, version, dir]) => ({ version, dir }))
    .filter((sdk) => VERSION.test(sdk.version)).sort((a, b) => compare(b.version, a.version));
  const matching = sdks.filter((sdk) => sdkMatches(req.sdk, sdk.version));
  const rule = `global.json: ${req.sdk.version}, rollForward ${req.sdk.rollForward}`;
  const fix = `Install .NET SDK ${req.sdk.version} from https://dotnet.microsoft.com/download and make sure "dotnet" on PATH finds it.`;
  let result;
  if (matching.length > 0) result = pass(".NET SDK", `${matching[0].version} (${rule})`);
  else if (sdks.length > 0) result = fail(".NET SDK", `no compatible SDK (${rule}); found ${sdks.map((s) => s.version).join(", ")}`, fix);
  else result = fail(".NET SDK", `not found (${rule})`, fix);
  return { result, sdks: [...matching, ...sdks.filter((sdk) => !matching.includes(sdk))] };
}
