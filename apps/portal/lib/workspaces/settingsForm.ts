import type { MembershipRole } from "../guards/types.ts";
import type { SettingsUpdate, SettingsView, WorkspaceUpdate, WorkspaceView } from "./settingsApi.ts";

/*
 * Pure rules of the BUS-17 workspace settings page (W02-T02, design W02.md §6). Presentation only: the API authorizes and
 * validates every request again and is authoritative.
 */

/** BUS-17 "Rol: O/A" (OD-W02-4): the page and its navigation entry are for Owner and Admin only. */
export function canManageSettings(role: MembershipRole): boolean {
  return role === "owner" || role === "admin";
}

export type WorkspaceValues = { name: string; locale: "tr" | "en"; timeZone: string };
export type DefaultsValues = { defaultAccessPolicy: "link_only" | "email_otp" };

/** The server's name rule as far as it decides equality: NFC, trimmed (WorkspaceRules.CheckName). */
export function normalizedName(name: string): string {
  return name.normalize("NFC").trim();
}

export function workspaceValues(workspace: WorkspaceView): WorkspaceValues {
  return { name: workspace.name, locale: workspace.locale, timeZone: workspace.timeZone };
}

export function defaultsValues(settings: SettingsView): DefaultsValues {
  return { defaultAccessPolicy: settings.defaultAccessPolicy };
}

/**
 * Only the members the user changed, so a concurrent change of another field is never overwritten by a stale value (the
 * tag still guards the whole resource). Null when nothing changed: the form does not send a request.
 * Billing country and currency are never part of the body (OD-W02-7: the billing flow changes them).
 */
export function workspaceChanges(loaded: WorkspaceView, values: WorkspaceValues): WorkspaceUpdate | null {
  const body: WorkspaceUpdate = {};
  if (normalizedName(values.name) !== normalizedName(loaded.name)) body.name = values.name;
  if (values.locale !== loaded.locale) body.locale = values.locale;
  if (values.timeZone !== loaded.timeZone) body.timeZone = values.timeZone;
  return Object.keys(body).length === 0 ? null : body;
}

/**
 * The defaults the user changed. The reminder default is never sent: only null is accepted until reminder policies exist
 * (N02, OD-W02-2), and it is already null. Retention is read-only (OD-W02-1, D-03 open) and never sent either.
 */
export function defaultsChanges(loaded: SettingsView, values: DefaultsValues): SettingsUpdate | null {
  return values.defaultAccessPolicy === loaded.defaultAccessPolicy ? null : { defaultAccessPolicy: values.defaultAccessPolicy };
}

export type FieldErrorKey = "required" | "tooLong" | "invalid";

/** The server's field code as the form's message key (unknown codes read as "invalid"). */
export function fieldErrorKey(code: string): FieldErrorKey {
  return code === "REQUIRED" ? "required" : code === "TOO_LONG" ? "tooLong" : "invalid";
}
