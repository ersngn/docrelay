/*
 * The approved visual matrix and baseline naming, shared by the Playwright spec (stories.spec.ts) and
 * the fast baseline preflight (check-baselines.ts) so the two can never disagree. The expected set is
 * derived from the built Storybook index: every story not tagged `no-visual` × theme × locale × width.
 * Plain TypeScript without Node or Playwright imports (runs under Node type stripping and Playwright).
 */
import { DOCRELAY_WIDTHS } from "../.storybook/viewports.ts";

export const THEMES = ["light", "dark"] as const;
export const LOCALES = ["tr", "en"] as const;
export const WIDTHS = DOCRELAY_WIDTHS;

export type Theme = (typeof THEMES)[number];
export type Locale = (typeof LOCALES)[number];

export type IndexEntry = { id: string; type: string; title: string; name: string; tags?: string[] };
export type StorybookIndex = { entries: Record<string, IndexEntry> };

export function visualStories(index: StorybookIndex): IndexEntry[] {
  return Object.values(index.entries).filter((e) => e.type === "story" && !e.tags?.includes("no-visual"));
}

export function snapshotName(id: string, theme: Theme, locale: Locale, width: number): string {
  return `${id}--${theme}-${locale}-${width}.png`;
}

/** Expected baseline file name → its story. */
export function expectedSnapshots(index: StorybookIndex): Map<string, IndexEntry> {
  const expected = new Map<string, IndexEntry>();
  for (const story of visualStories(index)) {
    for (const theme of THEMES) for (const locale of LOCALES) for (const width of WIDTHS) expected.set(snapshotName(story.id, theme, locale, width), story);
  }
  return expected;
}

const WELL_FORMED = new RegExp(`^[a-z0-9-]+--[a-z0-9-]+--(${THEMES.join("|")})-(${LOCALES.join("|")})-(${WIDTHS.join("|")})\\.png$`);

export interface BaselineReport {
  ok: boolean;
  expected: number;
  present: number;
  missing: string[];
  /** Well-formed names that no current story produces. */
  orphaned: string[];
  /** Names outside the naming scheme or the approved theme/locale/width matrix. */
  malformed: string[];
  incompleteStories: { story: string; id: string; missing: number; of: number }[];
}

export function checkBaselines(index: StorybookIndex, files: readonly string[]): BaselineReport {
  const expected = expectedSnapshots(index);
  const pngs = files.filter((f) => !f.startsWith("."));
  const have = new Set(pngs);
  const missing = [...expected.keys()].filter((n) => !have.has(n)).sort();
  const malformed = pngs.filter((f) => !WELL_FORMED.test(f)).sort();
  const orphaned = pngs.filter((f) => WELL_FORMED.test(f) && !expected.has(f)).sort();
  const perStory = THEMES.length * LOCALES.length * WIDTHS.length;
  const missingByStory = new Map<string, number>();
  for (const name of missing) {
    const id = expected.get(name)!.id;
    missingByStory.set(id, (missingByStory.get(id) ?? 0) + 1);
  }
  const incompleteStories = visualStories(index)
    .filter((s) => missingByStory.has(s.id))
    .map((s) => ({ story: `${s.title} / ${s.name}`, id: s.id, missing: missingByStory.get(s.id)!, of: perStory }));
  return {
    ok: missing.length === 0 && orphaned.length === 0 && malformed.length === 0,
    expected: expected.size,
    present: pngs.length - malformed.length - orphaned.length,
    missing,
    orphaned,
    malformed,
    incompleteStories,
  };
}
