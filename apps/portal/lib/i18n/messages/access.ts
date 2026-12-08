import type { DenialReason } from "../../guards/types.ts";
import type { Locale } from "../locales.ts";

/*
 * Access states, placeholders and the portal entry page. Server-side only. Denial texts follow
 * UX_Screen_Spec.md §09 (401/403/404/5xx) and never include ids, names or tokens (F05-T02 strings,
 * migrated unchanged).
 */
type DenialCopy = { title: string; body: string };
type SurfaceDenials = Record<Exclude<DenialReason, "not-found">, DenialCopy>;

const en = {
  entry: {
    title: "DocRelay portal",
    body: "Sign in to continue. This portal is still in development.",
    signIn: "Sign in",
    signedInTitle: "You're signed in",
    signedInBody: "Workspaces arrive in a later release. There is nothing to show here yet.",
    signOut: "Sign out",
    signOutFailed: "We couldn't sign you out. Try again.",
  },
  placeholder: {
    workspaceTitle: "Workspace",
    workspaceBody: "The screens for this area are added in later steps.",
    recipientTitle: "Document request",
    recipientBody: "Request details are added in later steps.",
    opsTitle: "Operations overview",
    opsBody: "Operations dashboards are added in later steps.",
  },
  denied: {
    business: {
      unauthenticated: { title: "Your session has ended", body: "Please sign in again." },
      expired: { title: "Your session has ended", body: "Please sign in again." },
      forbidden: { title: "You can't access this resource", body: "You can't access this resource or it no longer exists." },
      unavailable: { title: "Access can't be verified right now", body: "The action could not be completed. Check the status and try again." },
    } satisfies SurfaceDenials,
    recipient: {
      unauthenticated: { title: "The link could not be verified", body: "Open the link again or contact the organisation that sent the request." },
      expired: { title: "This link has expired", body: "Open the link again or contact the organisation that sent the request." },
      forbidden: { title: "You can't access this request", body: "Contact the organisation that sent the request." },
      unavailable: { title: "Access can't be verified right now", body: "Request details are not shown until the link is verified. Try again later." },
    } satisfies SurfaceDenials,
    ops: {
      unauthenticated: { title: "Operations session required", body: "Sign in with the separate operations session and MFA." },
      expired: { title: "Operations session ended", body: "Sign in again with the separate operations session and MFA." },
      forbidden: { title: "You can't access this operations area", body: "Your platform permissions don't cover this area." },
      unavailable: { title: "Access can't be verified right now", body: "The action could not be completed. Check the status and try again." },
    } satisfies SurfaceDenials,
  },
};

export type AccessMessages = typeof en;

const tr: AccessMessages = {
  entry: {
    title: "DocRelay portalı",
    body: "Devam etmek için giriş yapın. Bu portal geliştirme aşamasındadır.",
    signIn: "Giriş yap",
    signedInTitle: "Giriş yaptınız",
    signedInBody: "Çalışma alanları sonraki bir sürümde gelecek. Burada henüz gösterilecek bir şey yok.",
    signOut: "Oturumu kapat",
    signOutFailed: "Oturumunuz kapatılamadı. Tekrar deneyin.",
  },
  placeholder: {
    workspaceTitle: "Çalışma alanı",
    workspaceBody: "Bu alanın ekranları sonraki adımlarda eklenecek.",
    recipientTitle: "Belge talebi",
    recipientBody: "Talep ayrıntıları sonraki adımlarda eklenecek.",
    opsTitle: "Operasyon özeti",
    opsBody: "Operasyon panoları sonraki adımlarda eklenecek.",
  },
  denied: {
    business: {
      unauthenticated: { title: "Oturumunuz sona erdi", body: "Tekrar giriş yapın." },
      expired: { title: "Oturumunuz sona erdi", body: "Tekrar giriş yapın." },
      forbidden: { title: "Bu kaynağa erişemiyorsunuz", body: "Bu kaynağa erişemiyorsunuz veya artık mevcut değil." },
      unavailable: { title: "Erişim şu anda doğrulanamıyor", body: "İşlem tamamlanamadı. Durumu kontrol edip tekrar deneyin." },
    },
    recipient: {
      unauthenticated: { title: "Bağlantı doğrulanamadı", body: "Bağlantıyı yeniden açın veya talebi gönderen kuruma ulaşın." },
      expired: { title: "Bağlantının süresi doldu", body: "Bağlantıyı yeniden açın veya talebi gönderen kuruma ulaşın." },
      forbidden: { title: "Bu talebe erişemiyorsunuz", body: "Talebi gönderen kuruma ulaşın." },
      unavailable: { title: "Erişim şu anda doğrulanamıyor", body: "Bağlantı doğrulanmadan talep ayrıntıları gösterilmez. Daha sonra tekrar deneyin." },
    },
    ops: {
      unauthenticated: { title: "Operasyon oturumu gerekli", body: "Ayrı operasyon oturumuyla ve MFA ile giriş yapın." },
      expired: { title: "Operasyon oturumu sona erdi", body: "Ayrı operasyon oturumuyla ve MFA ile tekrar giriş yapın." },
      forbidden: { title: "Bu operasyon alanına erişemiyorsunuz", body: "Platform yetkiniz bu alan için yeterli değil." },
      unavailable: { title: "Erişim şu anda doğrulanamıyor", body: "İşlem tamamlanamadı. Durumu kontrol edip tekrar deneyin." },
    },
  },
};

export const access: Record<Locale, AccessMessages> = { tr, en };
