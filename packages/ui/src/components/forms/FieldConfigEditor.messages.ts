import type { RequirementType } from "../../requirement-fields/draft";
import type { FieldErrorCode } from "../../requirement-fields/text";

/** All user-facing text of FieldConfigEditor (TR/EN defaults below; callers may supply their own). */
export interface FieldConfigEditorMessages {
  title: string;
  label: string;
  helpText: string;
  helpTextHint: string;
  fieldKey: string;
  fieldKeyHint: string;
  type: string;
  types: Record<RequirementType, string>;
  required: string;
  allowedFormats: string;
  maxFiles: string;
  maxSize: string;
  maxSizeHint: (maxMegabytes: string) => string;
  minLength: string;
  maxLength: string;
  min: string;
  max: string;
  numberHint: string;
  scale: string;
  minDate: string;
  maxDate: string;
  options: string;
  optionValue: string;
  addOption: string;
  optionLabel: (n: number) => string;
  moveUp: (n: number) => string;
  moveDown: (n: number) => string;
  removeOption: (n: number) => string;
  counter: (count: number, max: number) => string;
  errors: Record<FieldErrorCode, string>;
}

export const FIELD_CONFIG_EDITOR_MESSAGES: Record<"tr" | "en", FieldConfigEditorMessages> = {
  tr: {
    title: "Alan ayarları",
    label: "Alan adı",
    helpText: "Yardım metni",
    helpTextHint: "Alıcıya gösterilir (isteğe bağlı).",
    fieldKey: "Alan anahtarı",
    fieldKeyHint: "Alan adından bir kez üretilir; ad değişse de aynı kalır.",
    type: "Tür",
    types: { file: "Dosya yükleme", short_text: "Kısa metin", long_text: "Uzun metin", number: "Sayı", date: "Tarih", single_choice: "Tek seçim" },
    required: "Zorunlu",
    allowedFormats: "İzin verilen biçimler",
    maxFiles: "En fazla dosya sayısı",
    maxSize: "En büyük dosya boyutu (MB)",
    maxSizeHint: (max) => `1 MB = 1.000.000 bayt; en fazla ${max} MB.`,
    minLength: "En az karakter",
    maxLength: "En fazla karakter",
    min: "En küçük değer",
    max: "En büyük değer",
    numberHint: "Ondalık ayıracı olarak virgül veya nokta; en fazla 15 basamak.",
    scale: "Ondalık basamak",
    minDate: "En erken tarih",
    maxDate: "En geç tarih",
    options: "Seçenekler",
    optionValue: "Seçenek kimliği",
    addOption: "Seçenek ekle",
    optionLabel: (n) => `${n}. seçenek`,
    moveUp: (n) => `${n}. seçeneği yukarı taşı`,
    moveDown: (n) => `${n}. seçeneği aşağı taşı`,
    removeOption: (n) => `${n}. seçeneği kaldır`,
    counter: (count, max) => `${count}/${max}`,
    errors: {
      REQUIRED: "Bu alan zorunludur.",
      TOO_LONG: "Çok uzun.",
      TOO_SHORT: "Çok kısa.",
      OUT_OF_RANGE: "Değer izin verilen aralığın dışında.",
      INVALID_FORMAT: "Biçim geçersiz.",
      INVALID: "Değer geçersiz.",
    },
  },
  en: {
    title: "Field settings",
    label: "Field name",
    helpText: "Help text",
    helpTextHint: "Shown to the recipient (optional).",
    fieldKey: "Field key",
    fieldKeyHint: "Generated once from the field name; it stays the same when the name changes.",
    type: "Type",
    types: { file: "File upload", short_text: "Short text", long_text: "Long text", number: "Number", date: "Date", single_choice: "Single choice" },
    required: "Required",
    allowedFormats: "Allowed formats",
    maxFiles: "Maximum number of files",
    maxSize: "Maximum file size (MB)",
    maxSizeHint: (max) => `1 MB = 1,000,000 bytes; at most ${max} MB.`,
    minLength: "Minimum characters",
    maxLength: "Maximum characters",
    min: "Minimum value",
    max: "Maximum value",
    numberHint: "Comma or period as the decimal separator; at most 15 digits.",
    scale: "Decimal places",
    minDate: "Earliest date",
    maxDate: "Latest date",
    options: "Options",
    optionValue: "Option ID",
    addOption: "Add option",
    optionLabel: (n) => `Option ${n}`,
    moveUp: (n) => `Move option ${n} up`,
    moveDown: (n) => `Move option ${n} down`,
    removeOption: (n) => `Remove option ${n}`,
    counter: (count, max) => `${count}/${max}`,
    errors: {
      REQUIRED: "This field is required.",
      TOO_LONG: "Too long.",
      TOO_SHORT: "Too short.",
      OUT_OF_RANGE: "The value is outside the allowed range.",
      INVALID_FORMAT: "The format is not valid.",
      INVALID: "The value is not valid.",
    },
  },
};
