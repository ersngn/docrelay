/*
 * E2E-ONLY placeholder (I01-T02). Compiled only when the build sets DOCRELAY_PORTAL_E2E_FIXTURES=1 (see next.config.mjs
 * `pageExtensions`); normal and production builds do not contain this route. It stands in for the Privacy Notice so
 * the browser tests can follow the link. It is NOT legal text.
 */
export default function SyntheticPrivacyNotice() {
  return (
    <main className="mx-auto flex max-w-[40rem] flex-col gap-3 p-6">
      <h1 className="type-page">Synthetic privacy notice placeholder</h1>
      <p className="type-body">Not legal text. Test fixture only.</p>
      <p className="type-body" lang="tr">Yasal metin değildir. Yalnızca test sayfasıdır.</p>
    </main>
  );
}
