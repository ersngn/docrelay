import assert from "node:assert/strict";
import { test } from "node:test";

import { cn } from "../src/lib/cn.ts";

test("later dr-* colour utilities override earlier ones", () => {
  assert.equal(cn("bg-dr-primary", "bg-dr-surface"), "bg-dr-surface");
  assert.equal(cn("text-dr-text", "text-dr-muted"), "text-dr-muted");
});

test("colour and size utilities do not collide", () => {
  assert.equal(cn("text-dr-text", "text-sm"), "text-dr-text text-sm");
  assert.equal(cn("rounded-dr-md", "p-2", false && "hidden"), "rounded-dr-md p-2");
});
