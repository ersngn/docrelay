import type { QuotaDimension, SubscriptionStatus } from "../../billing/billingReads.ts";
import type { Locale } from "../locales.ts";

/*
 * BUS-18 Billing & usage and the workspace home usage card (B01-T03; design §5.9, OD-B01-8). No checkout, price or payment
 * copy: paid plans are not available, and the text says so plainly. Server-side only.
 */
const en = {
  documentTitle: "Billing & usage",
  heading: "Billing & usage",
  intro: "Your plan status and how much of each limit this workspace uses.",
  plan: {
    heading: "Plan",
    statusLabel: "Status",
    trialEndsLabel: "Trial ends",
    trialEndedLabel: "Trial ended",
    periodEndsLabel: "Current period ends",
    statuses: {
      trialing: "Trial",
      active: "Active",
      past_due: "Payment overdue",
      suspended: "Suspended",
      cancelled: "Cancelled",
      expired: "Trial ended",
    } satisfies Record<SubscriptionStatus, string>,
    expiredTitle: "Your trial has ended",
    expiredBody: "Actions that need a plan are not available. Paid plans are not available yet.",
  },
  usage: {
    heading: "Usage",
    asOf: "As of {time}",
    dimensions: { seats: "Members", active_collections: "Active collections", storage_bytes: "Storage" } satisfies Record<QuotaDimension, string>,
    value: "{used} of {limit}",
    reserved: "Includes {reserved} in progress",
    overLimit: "Over the limit",
    overLimitNote: "Deliveries already in progress may use a small extra allowance. New work is not started above the limit.",
  },
  pricing: {
    heading: "Plans and pricing",
    body: "Pricing is not available yet. No payment is taken.",
  },
  unprovisioned: {
    title: "Your trial is being set up",
    body: "This usually takes a few moments. Reload the page to check again.",
  },
  unavailable: {
    title: "Billing details couldn't be loaded",
    body: "Try again in a moment.",
    retry: "Try again",
  },
  loading: "Loading billing details",
  card: {
    heading: "Usage",
    trialEnds: "Trial ends {date}",
    expired: "Trial ended",
    link: "View billing & usage",
    unprovisioned: "Your trial is being set up.",
    unavailable: "Usage couldn't be loaded.",
  },
};

export type BillingMessages = typeof en;

const tr: BillingMessages = {
  documentTitle: "Faturalama ve kullanım",
  heading: "Faturalama ve kullanım",
  intro: "Plan durumunuz ve bu çalışma alanının her limitten ne kadar kullandığı.",
  plan: {
    heading: "Abonelik planı",
    statusLabel: "Durum",
    trialEndsLabel: "Deneme bitişi",
    trialEndedLabel: "Deneme sona erdi",
    periodEndsLabel: "Geçerli dönem bitişi",
    statuses: {
      trialing: "Deneme",
      active: "Etkin",
      past_due: "Ödeme gecikti",
      suspended: "Askıya alındı",
      cancelled: "İptal edildi",
      expired: "Deneme sona erdi",
    },
    expiredTitle: "Deneme süreniz sona erdi",
    expiredBody: "Plan gerektiren işlemler kullanılamıyor. Ücretli planlar henüz sunulmuyor.",
  },
  usage: {
    heading: "Kullanım",
    asOf: "{time} itibarıyla",
    dimensions: { seats: "Üyeler", active_collections: "Etkin koleksiyonlar", storage_bytes: "Depolama" },
    value: "{used} / {limit}",
    reserved: "{reserved} işlemde olanlar dahil",
    overLimit: "Limit aşıldı",
    overLimitNote: "Devam eden teslimler küçük bir ek pay kullanabilir. Limitin üzerinde yeni işlem başlatılmaz.",
  },
  pricing: {
    heading: "Planlar ve fiyatlar",
    body: "Fiyatlar henüz sunulmuyor. Ödeme alınmaz.",
  },
  unprovisioned: {
    title: "Deneme süreniz hazırlanıyor",
    body: "Bu genellikle birkaç saniye sürer. Tekrar kontrol etmek için sayfayı yenileyin.",
  },
  unavailable: {
    title: "Faturalama bilgileri yüklenemedi",
    body: "Birazdan tekrar deneyin.",
    retry: "Tekrar dene",
  },
  loading: "Faturalama bilgileri yükleniyor",
  card: {
    heading: "Kullanım",
    trialEnds: "Deneme bitişi: {date}",
    expired: "Deneme sona erdi",
    link: "Faturalama ve kullanımı görüntüle",
    unprovisioned: "Deneme süreniz hazırlanıyor.",
    unavailable: "Kullanım bilgisi yüklenemedi.",
  },
};

export const billing: Record<Locale, BillingMessages> = { tr, en };
