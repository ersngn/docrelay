// F05-T01 inventory contract: every approved component has a per-component export, a stories file
// and a visual `Matrix` story (rendered at 320/390/768/1440 × light/dark × TR/EN by visual/).
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../", import.meta.url));
const pkg = JSON.parse(readFileSync(join(root, "package.json"), "utf8"));

/** Approved F05-T01 inventory (owner approval 2026-11-30): export subpath → component file. */
export const INVENTORY = {
  "./button": "src/components/actions/Button.tsx",
  "./icon-button": "src/components/actions/IconButton.tsx",
  "./link": "src/components/actions/Link.tsx",
  "./field": "src/components/forms/Field.tsx",
  "./text-field": "src/components/forms/TextField.tsx",
  "./textarea": "src/components/forms/Textarea.tsx",
  "./select": "src/components/forms/Select.tsx",
  "./checkbox": "src/components/forms/Checkbox.tsx",
  "./radio-group": "src/components/forms/RadioGroup.tsx",
  "./switch": "src/components/forms/Switch.tsx",
  "./tabs": "src/components/navigation/Tabs.tsx",
  "./breadcrumb": "src/components/navigation/Breadcrumb.tsx",
  "./skip-link": "src/components/navigation/SkipLink.tsx",
  "./dialog": "src/components/overlays/Dialog.tsx",
  "./drawer": "src/components/overlays/Drawer.tsx",
  "./toast": "src/components/feedback/Toast.tsx",
  "./banner": "src/components/feedback/Banner.tsx",
  "./inline-error": "src/components/feedback/InlineError.tsx",
  "./skeleton": "src/components/states/Skeleton.tsx",
  "./spinner": "src/components/states/Spinner.tsx",
  "./loading-state": "src/components/states/LoadingState.tsx",
  "./empty-state": "src/components/states/EmptyState.tsx",
  "./error-state": "src/components/states/ErrorState.tsx",
  "./badge": "src/components/status/Badge.tsx",
  "./status-badge": "src/components/status/StatusBadge.tsx",
  "./typography": "src/components/typography/Typography.tsx",
  // F05-T02 shell primitives (layouts compose these; route guards live in apps/portal).
  "./app-shell": "src/components/shell/AppShell.tsx",
  "./side-nav": "src/components/shell/SideNav.tsx",
  "./page-header": "src/components/shell/PageHeader.tsx",
  "./recipient-shell": "src/components/shell/RecipientShell.tsx",
  "./ops-shell": "src/components/shell/OpsShell.tsx",
  // T01-T02 shared requirement-field editor (T01 design D-10); the BUS-12 builder (T02) and K01 compose it.
  "./field-config-editor": "src/components/forms/FieldConfigEditor.tsx",
};

for (const [subpath, file] of Object.entries(INVENTORY)) {
  test(`${subpath} is exported from ${file} and has a Matrix story`, () => {
    assert.equal(pkg.exports[subpath], `./${file}`, `package.json exports["${subpath}"]`);
    assert.ok(existsSync(join(root, file)), `${file} exists`);
    const stories = join(root, file.replace(/\.tsx$/, ".stories.tsx"));
    assert.ok(existsSync(stories), `${stories} exists`);
    assert.match(readFileSync(stories, "utf8"), /export const Matrix\b/, "visual Matrix story");
  });
}

test("the typed status dictionary is exported", () => {
  assert.equal(pkg.exports["./status"], "./src/status/statuses.ts");
});

test("the requirement-field model is exported for consumers of the editor", () => {
  assert.equal(pkg.exports["./requirement-field-draft"], "./src/requirement-fields/draft.ts");
});

test("interactive components are client components and static ones are not", () => {
  const client = ["forms/FieldConfigEditor", "actions/Button", "actions/IconButton", "forms/Select", "forms/Checkbox", "forms/RadioGroup", "forms/Switch", "navigation/Tabs", "overlays/Dialog", "overlays/Drawer", "feedback/Toast"];
  for (const name of client) {
    const text = readFileSync(join(root, `src/components/${name}.tsx`), "utf8");
    assert.match(text, /^"use client";/, `${name} starts with "use client"`);
  }
  for (const name of ["status/Badge", "states/Skeleton", "typography/Typography", "navigation/Breadcrumb"]) {
    const text = readFileSync(join(root, `src/components/${name}.tsx`), "utf8");
    assert.doesNotMatch(text, /"use client"/, `${name} stays server-renderable`);
  }
});
