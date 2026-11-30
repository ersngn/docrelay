import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { ACCESS_STATUSES, COLLECTION_STATUSES, REQUIREMENT_STATUSES, type AccessStatus, type CollectionStatus, type RequirementStatus } from "../../status/statuses";
import { MatrixPage, MatrixSection, storyLocale, type StoryLocale } from "../../stories/support";
import { OverdueBadge, StatusBadge } from "./StatusBadge";

/*
 * Labels: TR is the approved §06 dictionary (approvedTrLabel). EN copy below is synthetic story text
 * pending the F05-T03 translation catalog; it is not an approved product label.
 */
const EN: Record<string, string> = {
  Draft: "Draft", Active: "Active", Completed: "Completed", Cancelled: "Cancelled", Archived: "Archived",
  Pending: "Awaiting document or information", Uploaded: "Security check in progress", ReadyForReview: "Awaiting review",
  Accepted: "Accepted", Rejected: "Changes required", NotApplicable: "Not required", Quarantined: "File could not be processed",
  Overdue: "Overdue", LinkExpired: "Link expired", Revoked: "Access revoked",
};
const label = (locale: StoryLocale, def: { key: string; approvedTrLabel: string }) => (locale === "tr" ? def.approvedTrLabel : (EN[def.key] ?? def.key));

const COPY = {
  tr: { title: "Durum rozeti", collection: "Koleksiyon", requirement: "Gereksinim", access: "Erişim", flag: "Gecikme işareti" },
  en: { title: "Status badge", collection: "Collection", requirement: "Requirement", access: "Access", flag: "Overdue flag" },
} as const;

const meta = {
  title: "Status/StatusBadge",
  component: StatusBadge,
  args: { kind: "collection", status: "active", label: "Aktif" },
} satisfies Meta<typeof StatusBadge>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const locale = storyLocale(globals);
    const t = COPY[locale];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.collection}>
          {(Object.keys(COLLECTION_STATUSES) as CollectionStatus[]).map((s) => (
            <StatusBadge key={s} kind="collection" status={s} label={label(locale, COLLECTION_STATUSES[s])} />
          ))}
        </MatrixSection>
        <MatrixSection title={t.requirement}>
          {(Object.keys(REQUIREMENT_STATUSES) as RequirementStatus[]).map((s) => (
            <StatusBadge key={s} kind="requirement" status={s} label={label(locale, REQUIREMENT_STATUSES[s])} />
          ))}
        </MatrixSection>
        <MatrixSection title={t.access}>
          {(Object.keys(ACCESS_STATUSES) as AccessStatus[]).map((s) => (
            <StatusBadge key={s} kind="access" status={s} label={label(locale, ACCESS_STATUSES[s])} />
          ))}
        </MatrixSection>
        <MatrixSection title={t.flag}>
          <StatusBadge kind="collection" status="active" label={label(locale, COLLECTION_STATUSES.active)} />
          <OverdueBadge label={locale === "tr" ? "Gecikmiş" : "Overdue"} />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const ToneIconAndLabelNotColourAlone: Story = {
  tags: ["no-visual"],
  render: () => (
    <div className="flex gap-2">
      <StatusBadge kind="collection" status="active" label="Aktif" />
      <StatusBadge kind="requirement" status="ready_for_review" label="İnceleme bekliyor" />
      <StatusBadge kind="access" status="revoked" label="Erişim iptal edildi" />
      <OverdueBadge label="Gecikmiş" />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const cases = [
      ["Aktif", "info", "Active", "play"],
      ["İnceleme bekliyor", "info", "ReadyForReview", "eye"],
      ["Erişim iptal edildi", "error", "Revoked", "lock"],
      ["Gecikmiş", "warning", "Overdue", "clock"],
    ] as const;
    for (const [text, tone, key, icon] of cases) {
      const badge = canvas.getByText(text).closest("[data-status]");
      await expect(badge).toHaveAttribute("data-status", key);
      await expect(badge).toHaveAttribute("data-tone", tone);
      const svg = badge?.querySelector("svg");
      await expect(svg).toHaveAttribute("aria-hidden", "true");
      await expect(svg).toHaveAttribute("data-icon", icon);
    }
  },
};
