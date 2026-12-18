/** All user-facing text of RequirementListEditor (TR/EN defaults below; callers may supply their own). */
export interface RequirementListEditorMessages {
  title: string;
  empty: string;
  untitled: string;
  required: string;
  optional: string;
  settingsTitle: string;
  settingsEmpty: string;
  /** Hidden prefix of a card's main button, before its visible label (WCAG 2.5.3: the visible text stays in the name). */
  editSettings: string;
  controls: (label: string) => string;
  moveUp: (label: string) => string;
  moveDown: (label: string) => string;
  position: string;
  positionOption: (position: number, count: number) => string;
  duplicate: (label: string) => string;
  remove: (label: string) => string;
  removeTitle: string;
  removeBody: (label: string) => string;
  removeConfirm: string;
  cancel: string;
  add: string;
  addName: string;
  addType: string;
  addSubmit: string;
  full: (max: number) => string;
  hasProblems: string;
  close: string;
  announceMoved: (position: number, count: number) => string;
  announceAdded: (label: string) => string;
  announceDuplicated: (label: string) => string;
  announceRemoved: (label: string) => string;
}

export const REQUIREMENT_LIST_EDITOR_MESSAGES: Record<"tr" | "en", RequirementListEditorMessages> = {
  tr: {
    title: "Gereksinimler",
    empty: "Henüz gereksinim yok. İlkini ekleyin.",
    untitled: "Adsız gereksinim",
    required: "zorunlu",
    optional: "isteğe bağlı",
    settingsTitle: "Alan ayarları",
    settingsEmpty: "Ayarlarını düzenlemek için bir gereksinim seçin.",
    editSettings: "Ayarları düzenle",
    controls: (label) => `${label} için işlemler`,
    moveUp: (label) => `Yukarı taşı: ${label}`,
    moveDown: (label) => `Aşağı taşı: ${label}`,
    position: "Sıra",
    positionOption: (position, count) => `${position} / ${count}`,
    duplicate: (label) => `Çoğalt: ${label}`,
    remove: (label) => `Kaldır: ${label}`,
    removeTitle: "Gereksinim kaldırılsın mı?",
    removeBody: (label) => `"${label}" bu şablondan kaldırılacak. Kaydedene kadar değişiklik sunucuya gönderilmez.`,
    removeConfirm: "Kaldır",
    cancel: "Vazgeç",
    add: "Gereksinim ekle",
    addName: "Gereksinim adı",
    addType: "Tür",
    addSubmit: "Ekle",
    full: (max) => `Bir şablonda en fazla ${max} gereksinim olabilir.`,
    hasProblems: "Düzeltilmesi gereken sorunlar var",
    close: "Kapat",
    announceMoved: (position, count) => `${count} gereksinim içinde ${position}. sıraya taşındı.`,
    announceAdded: (label) => `"${label}" eklendi.`,
    announceDuplicated: (label) => `"${label}" çoğaltıldı.`,
    announceRemoved: (label) => `"${label}" kaldırıldı.`,
  },
  en: {
    title: "Requirements",
    empty: "No requirements yet. Add the first one.",
    untitled: "Untitled requirement",
    required: "required",
    optional: "optional",
    settingsTitle: "Field settings",
    settingsEmpty: "Select a requirement to edit its settings.",
    editSettings: "Edit settings",
    controls: (label) => `Actions for ${label}`,
    moveUp: (label) => `Move up: ${label}`,
    moveDown: (label) => `Move down: ${label}`,
    position: "Position",
    positionOption: (position, count) => `${position} of ${count}`,
    duplicate: (label) => `Duplicate: ${label}`,
    remove: (label) => `Remove: ${label}`,
    removeTitle: "Remove this requirement?",
    removeBody: (label) => `"${label}" will be removed from this template. Nothing is sent to the server until you save.`,
    removeConfirm: "Remove",
    cancel: "Cancel",
    add: "Add requirement",
    addName: "Requirement name",
    addType: "Type",
    addSubmit: "Add",
    full: (max) => `A template can have at most ${max} requirements.`,
    hasProblems: "Has problems to fix",
    close: "Close",
    announceMoved: (position, count) => `Moved to position ${position} of ${count}.`,
    announceAdded: (label) => `"${label}" added.`,
    announceDuplicated: (label) => `"${label}" duplicated.`,
    announceRemoved: (label) => `"${label}" removed.`,
  },
};
