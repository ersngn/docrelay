/*
 * Typed status dictionary — UI_Design_System.md §06 and docs/design/tokens.json `status`.
 *
 * Owner decision (F05-T01, 2026-11-30): the approved mapping is authoritative. Status is always
 * tone + icon + label, never colour alone. Collection, Requirement and Access statuses are distinct
 * types; Overdue is an independent computed flag, not a lifecycle state. Statuses that only appear
 * in Figma sample screens (In review, Failed, Verified, Delivered, …) are NOT part of this dictionary.
 *
 * Collection and Requirement keys are the OpenAPI wire values (`@docrelay/api-types`). The API has no
 * recipient-access enum yet, so Access keys follow §06 (LinkExpired, Revoked) in the same snake_case.
 */
import type { components } from "@docrelay/api-types";

export type CollectionStatus = components["schemas"]["CollectionStatus"];
export type RequirementStatus = components["schemas"]["RequirementStatus"];
export type AccessStatus = "link_expired" | "revoked";

export type StatusTone = "neutral" | "info" | "success" | "warning" | "error";
/** Icon names from §06; StatusBadge maps them to Lucide icons. */
export type StatusIcon = "file" | "play" | "check" | "x" | "archive" | "clock" | "shield" | "eye" | "alert" | "minus" | "shield-alert" | "link" | "lock";

export interface StatusDefinition {
  /** Dictionary key in tokens.json. */
  readonly key: string;
  readonly tone: StatusTone;
  readonly icon: StatusIcon;
  /**
   * Approved Turkish label from §06. English labels are not in the approved design source; callers
   * pass localized text (the translation catalog belongs to F05-T03).
   */
  readonly approvedTrLabel: string;
}

const def = (key: string, tone: StatusTone, icon: StatusIcon, approvedTrLabel: string): StatusDefinition =>
  Object.freeze({ key, tone, icon, approvedTrLabel });

export const COLLECTION_STATUSES: Readonly<Record<CollectionStatus, StatusDefinition>> = Object.freeze({
  draft: def("Draft", "neutral", "file", "Taslak"),
  active: def("Active", "info", "play", "Aktif"),
  completed: def("Completed", "success", "check", "Tamamlandı"),
  cancelled: def("Cancelled", "neutral", "x", "İptal edildi"),
  archived: def("Archived", "neutral", "archive", "Arşivlendi"),
});

export const REQUIREMENT_STATUSES: Readonly<Record<RequirementStatus, StatusDefinition>> = Object.freeze({
  pending: def("Pending", "neutral", "clock", "Belge/bilgi bekleniyor"),
  uploaded: def("Uploaded", "info", "shield", "Güvenlik kontrolünde"),
  ready_for_review: def("ReadyForReview", "info", "eye", "İnceleme bekliyor"),
  accepted: def("Accepted", "success", "check", "Kabul edildi"),
  rejected: def("Rejected", "error", "alert", "Düzeltme gerekli"),
  not_applicable: def("NotApplicable", "neutral", "minus", "Gerekli değil"),
  quarantined: def("Quarantined", "error", "shield-alert", "Dosya işlenemedi"),
});

export const ACCESS_STATUSES: Readonly<Record<AccessStatus, StatusDefinition>> = Object.freeze({
  link_expired: def("LinkExpired", "warning", "link", "Bağlantı süresi doldu"),
  revoked: def("Revoked", "error", "lock", "Erişim iptal edildi"),
});

/** Computed overdue flag (shown next to, never instead of, the lifecycle status). */
export const OVERDUE: StatusDefinition = def("Overdue", "warning", "clock", "Gecikmiş");

export type StatusRef =
  | { kind: "collection"; status: CollectionStatus }
  | { kind: "requirement"; status: RequirementStatus }
  | { kind: "access"; status: AccessStatus };

export function statusDefinition(ref: StatusRef): StatusDefinition {
  switch (ref.kind) {
    case "collection":
      return COLLECTION_STATUSES[ref.status];
    case "requirement":
      return REQUIREMENT_STATUSES[ref.status];
    case "access":
      return ACCESS_STATUSES[ref.status];
  }
}
