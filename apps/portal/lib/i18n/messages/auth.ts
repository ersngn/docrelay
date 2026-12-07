import type { Locale } from "../locales.ts";

/*
 * Registration and account completion (UX AUTH-02, AUTH-03; ADR-015 A2 and A3).
 *
 * Rules these texts follow:
 *  - enumeration safety: nothing says whether an address already has an account, is pending or is
 *    confirmed, and the acknowledgement is the same sentence in every case;
 *  - no delivery claim: the API queues a message, so the text says a link "will be sent if the address
 *    can be used", never that it arrived;
 *  - one answer for a link that is invalid, expired or already used (the API gives one answer);
 *  - no trial, price, workspace or sign-in promise: none of them exists at this step.
 * `{name}` marks a value the component fills in.
 */
const en = {
  frame: {
    headline: ["Collect documents.", "Get work done."],
    body: "A simpler way to request, review and complete document collections — in one secure workspace.",
    exampleTitle: "Supplier onboarding",
    exampleStatus: "3 of 5 requirements accepted",
    footer: "Built for every team.  ·  Türkiye + Global",
  },
  signup: {
    documentTitle: "Create your account · DocRelay",
    title: "Create your account",
    subtitle: "Enter your work email. We'll send a link to verify it, and then you can finish setting up your account.",
    emailLabel: "Work email",
    privacy: "We use your email address to create and verify your account. Read the {link}.",
    privacyLink: "Privacy Notice",
    submit: "Continue with email",
    haveAccount: "Already have an account?",
    signIn: "Go to sign in",
  },
  acknowledgement: {
    title: "Check your inbox",
    body: "If an account can be created for {email}, we'll send a verification link to that address. It can take a few minutes to arrive.",
    expiry: "For your security, the link works once and expires after a limited time.",
    notReceived: "Didn't get it? Check your spam folder, or request a new link.",
    resend: "Send a new link",
    resendWait: "You can request another link in {seconds} seconds.",
    resent: "If the address can be used, a new verification link will be sent.",
    changeEmail: "Use a different email address",
  },
  completion: {
    documentTitle: "Complete your account · DocRelay",
    title: "Complete your account",
    subtitle: "Choose the name your colleagues will see and a password for signing in.",
    displayNameLabel: "Full name",
    passwordLabel: "Password",
    passwordHint: "At least 12 characters. A long passphrase works well.",
    showPassword: "Show password",
    hidePassword: "Hide password",
    privacy: "How we handle your personal data is described in the {link}.",
    privacyLink: "Privacy Notice",
    termsLabel: "I accept the {link}",
    termsLink: "Terms of Service",
    termsVersion: "Version {version}",
    marketingLabel: "Send me product updates by email",
    marketingHint: "Optional. Your account doesn't depend on it.",
    submit: "Activate account",
  },
  link: {
    missingTitle: "Open the link from your email",
    missingBody: "To complete your account, open the verification link we sent you. If you can't find it, request a new one.",
    invalidTitle: "This link can't be used",
    invalidBody: "The verification link is invalid, has expired or was already used. Request a new link to continue.",
    resendTitle: "Request a new link",
    resendEmailLabel: "Work email",
    resendSubmit: "Send a new link",
  },
  activated: {
    title: "Your account is ready",
    body: "Your email address is verified and your password is set.",
    signInUnavailable: "Sign-in isn't available yet. You don't need to do anything else for now.",
    home: "Go to the portal home",
  },
  closed: {
    title: "Registration isn't open yet",
    body: "New accounts can't be created at the moment.",
  },
  fieldError: {
    emailRequired: "Enter your email address.",
    emailInvalid: "Enter a valid email address, such as name@company.com.",
    emailNonAscii: "Use an address without accented or special letters, such as name@company.com.",
    emailTooLong: "Use an address of 254 characters or fewer.",
    displayNameRequired: "Enter your name.",
    displayNameTooLong: "Use 120 characters or fewer.",
    passwordRequired: "Enter a password.",
    passwordTooShort: "Use at least 12 characters.",
    passwordTooLong: "Use 128 characters or fewer.",
    passwordRejected: "Choose a different password.",
    termsRequired: "Accept the Terms of Service to continue.",
    invalid: "Check this field and try again.",
  },
  formError: {
    title: "We couldn't complete that",
    rateLimited: "Too many attempts. Try again later.",
    rateLimitedMinutes: "Too many attempts. Try again in about {minutes} minutes.",
    rateLimitedSeconds: "Too many attempts. Try again in {seconds} seconds.",
    unavailable: "DocRelay is temporarily unavailable. Try again in a few minutes.",
    network: "We couldn't reach DocRelay. Check your connection and try again.",
    sessionExpired: "This page was open for too long. Try again.",
    unexpected: "Something went wrong on our side. Try again.",
    activationUnconfirmed: "We couldn't confirm that your account was activated. Try again. If the link is then reported as used, your account is already active.",
    termsChanged: "The terms were updated while this page was open. Show the current version and accept it to continue. You won't need to open the link again.",
    showCurrentTerms: "Show the current version",
  },
};

export type AuthMessages = typeof en;

const tr: AuthMessages = {
  frame: {
    headline: ["Belgeleri toplayın.", "İşinizi tamamlayın."],
    body: "Belge taleplerini göndermenin, incelemenin ve tamamlamanın daha kolay yolu — tek ve güvenli bir çalışma alanında.",
    exampleTitle: "Tedarikçi kabulü",
    exampleStatus: "5 gereksinimden 3'ü kabul edildi",
    footer: "Her ekip için.  ·  Türkiye + Global",
  },
  signup: {
    documentTitle: "Hesabınızı oluşturun · DocRelay",
    title: "Hesabınızı oluşturun",
    subtitle: "İş e-postanızı girin. Adresinizi doğrulamanız için bir bağlantı göndeririz; ardından hesabınızı tamamlayabilirsiniz.",
    emailLabel: "İş e-postası",
    privacy: "E-posta adresinizi hesabınızı oluşturmak ve doğrulamak için kullanırız. Ayrıntılar için {link} metnini okuyun.",
    privacyLink: "Gizlilik Bildirimi",
    submit: "E-postayla devam et",
    haveAccount: "Zaten hesabınız var mı?",
    signIn: "Girişe git",
  },
  acknowledgement: {
    title: "Gelen kutunuzu kontrol edin",
    body: "{email} adresiyle bir hesap oluşturulabiliyorsa bu adrese bir doğrulama bağlantısı göndereceğiz. Ulaşması birkaç dakika sürebilir.",
    expiry: "Güvenliğiniz için bağlantı yalnızca bir kez kullanılabilir ve sınırlı bir süre sonra geçerliliğini yitirir.",
    notReceived: "E-posta gelmedi mi? İstenmeyen e-posta klasörünü kontrol edin veya yeni bir bağlantı isteyin.",
    resend: "Yeni bağlantı gönder",
    resendWait: "{seconds} saniye sonra yeniden bağlantı isteyebilirsiniz.",
    resent: "Adres kullanılabiliyorsa yeni bir doğrulama bağlantısı gönderilecek.",
    changeEmail: "Farklı bir e-posta adresi kullan",
  },
  completion: {
    documentTitle: "Hesabınızı tamamlayın · DocRelay",
    title: "Hesabınızı tamamlayın",
    subtitle: "Ekip arkadaşlarınızın göreceği adı ve giriş için kullanacağınız parolayı belirleyin.",
    displayNameLabel: "Ad soyad",
    passwordLabel: "Parola",
    passwordHint: "En az 12 karakter. Uzun bir parola cümlesi iyi bir seçimdir.",
    showPassword: "Parolayı göster",
    hidePassword: "Parolayı gizle",
    privacy: "Kişisel verilerinizi nasıl işlediğimiz {link} metninde açıklanır.",
    privacyLink: "Gizlilik Bildirimi",
    termsLabel: "{link} belgesini kabul ediyorum",
    termsLink: "Kullanım Şartları",
    termsVersion: "Sürüm {version}",
    marketingLabel: "Ürün güncellemelerini e-postayla almak istiyorum",
    marketingHint: "İsteğe bağlı. Hesabınız buna bağlı değildir.",
    submit: "Hesabı etkinleştir",
  },
  link: {
    missingTitle: "E-postanızdaki bağlantıyı açın",
    missingBody: "Hesabınızı tamamlamak için size gönderdiğimiz doğrulama bağlantısını açın. Bulamıyorsanız yeni bir bağlantı isteyin.",
    invalidTitle: "Bu bağlantı kullanılamıyor",
    invalidBody: "Doğrulama bağlantısı geçersiz, süresi dolmuş veya daha önce kullanılmış. Devam etmek için yeni bir bağlantı isteyin.",
    resendTitle: "Yeni bağlantı isteyin",
    resendEmailLabel: "İş e-postası",
    resendSubmit: "Yeni bağlantı gönder",
  },
  activated: {
    title: "Hesabınız hazır",
    body: "E-posta adresiniz doğrulandı ve parolanız belirlendi.",
    signInUnavailable: "Giriş henüz kullanıma açılmadı. Şimdilik başka bir şey yapmanız gerekmiyor.",
    home: "Portal ana sayfasına git",
  },
  closed: {
    title: "Kayıt henüz açık değil",
    body: "Şu anda yeni hesap oluşturulamıyor.",
  },
  fieldError: {
    emailRequired: "E-posta adresinizi girin.",
    emailInvalid: "Geçerli bir e-posta adresi girin; örneğin ad@sirket.com.",
    emailNonAscii: "Türkçe karakter veya özel harf içermeyen bir adres kullanın; örneğin ad@sirket.com.",
    emailTooLong: "En fazla 254 karakterlik bir adres kullanın.",
    displayNameRequired: "Adınızı girin.",
    displayNameTooLong: "En fazla 120 karakter kullanın.",
    passwordRequired: "Bir parola girin.",
    passwordTooShort: "En az 12 karakter kullanın.",
    passwordTooLong: "En fazla 128 karakter kullanın.",
    passwordRejected: "Farklı bir parola seçin.",
    termsRequired: "Devam etmek için Kullanım Şartları'nı kabul edin.",
    invalid: "Bu alanı kontrol edip tekrar deneyin.",
  },
  formError: {
    title: "İşlem tamamlanamadı",
    rateLimited: "Çok fazla deneme yapıldı. Daha sonra tekrar deneyin.",
    rateLimitedMinutes: "Çok fazla deneme yapıldı. Yaklaşık {minutes} dakika sonra tekrar deneyin.",
    rateLimitedSeconds: "Çok fazla deneme yapıldı. {seconds} saniye sonra tekrar deneyin.",
    unavailable: "DocRelay şu anda geçici olarak kullanılamıyor. Birkaç dakika sonra tekrar deneyin.",
    network: "DocRelay'e ulaşılamadı. Bağlantınızı kontrol edip tekrar deneyin.",
    sessionExpired: "Bu sayfa uzun süredir açıktı. Tekrar deneyin.",
    unexpected: "Beklenmeyen bir sorun oluştu. Tekrar deneyin.",
    activationUnconfirmed: "Hesabınızın etkinleştirildiğini doğrulayamadık. Tekrar deneyin. Bağlantının kullanılmış olduğu bildirilirse hesabınız zaten etkindir.",
    termsChanged: "Bu sayfa açıkken şartlar güncellendi. Devam etmek için güncel sürümü görüntüleyip kabul edin. Bağlantıyı yeniden açmanız gerekmez.",
    showCurrentTerms: "Güncel sürümü göster",
  },
};

export const auth: Record<Locale, AuthMessages> = { tr, en };
