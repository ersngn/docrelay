/*
 * Fast baseline preflight (seconds, no browser): compares the committed Linux baselines with the set
 * the built Storybook requires (visual/matrix.ts). Reports missing, orphaned and malformed files and
 * incomplete stories, and exits 1 on any of them. It never skips anything by itself: CI still compares
 * every baseline that exists, and the job fails if this check failed.
 *
 *   node visual/check-baselines.ts [storybook-static/index.json] [baseline dir]
 */
import { appendFileSync, existsSync, readdirSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

import { checkBaselines, type StorybookIndex } from "./matrix.ts";

const indexPath = process.argv[2] ?? fileURLToPath(new URL("../storybook-static/index.json", import.meta.url));
const baselineDir = process.argv[3] ?? fileURLToPath(new URL("../../../tests/fixtures/synthetic/ui-visual/", import.meta.url));

if (!existsSync(indexPath)) {
  console.error(`${indexPath} is missing: run \`pnpm --filter @docrelay/ui build-storybook\` first.`);
  process.exit(2);
}

const index = JSON.parse(readFileSync(indexPath, "utf8")) as StorybookIndex;
const files = existsSync(baselineDir) ? readdirSync(baselineDir).filter((f) => f.endsWith(".png") || !f.startsWith(".")) : [];
const r = checkBaselines(index, files);

const lines = [
  `Visual baselines: ${r.present} present / ${r.expected} expected — missing ${r.missing.length}, orphaned ${r.orphaned.length}, malformed ${r.malformed.length}.`,
  ...r.incompleteStories.map((s) => `  incomplete: ${s.story} (${s.id}) — ${s.missing}/${s.of} missing`),
  ...r.orphaned.map((f) => `  orphaned: ${f}`),
  ...r.malformed.map((f) => `  malformed: ${f}`),
];
if (!r.ok && r.missing.length > 0) {
  lines.push(
    "Missing baselines are created only on request: run the CI workflow manually (workflow_dispatch, visual_mode=candidates) on this branch,",
    "review the uploaded renders and commit the approved ones to tests/fixtures/synthetic/ui-visual/ (docs/development/FRONTEND_TOOLING.md).",
  );
}
console.log(lines.join("\n"));

if (process.env.GITHUB_STEP_SUMMARY) {
  appendFileSync(process.env.GITHUB_STEP_SUMMARY, `### Visual baseline preflight\n\n\`\`\`\n${lines.join("\n")}\n\`\`\`\n`);
}
process.exit(r.ok ? 0 : 1);
