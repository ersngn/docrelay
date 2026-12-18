/** BUS-11 is read by every role; the BUS-12 builder is Owner, Admin and Member (presentation only; the API authorizes). */
export function canEditTemplates(role: "owner" | "admin" | "member" | "viewer"): boolean {
  return role !== "viewer";
}
