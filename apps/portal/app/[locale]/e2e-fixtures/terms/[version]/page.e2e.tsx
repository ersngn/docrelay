/*
 * E2E-ONLY placeholder (I01-T02). Compiled only when the build sets DOCRELAY_PORTAL_E2E_FIXTURES=1 (see next.config.mjs
 * `pageExtensions`); normal and production builds do not contain this route. It stands in for the Terms of Service
 * page of a synthetic version so the browser tests can follow the link. It is NOT legal text.
 */
export const dynamic = "force-dynamic";

export default async function SyntheticTerms({ params }: { params: Promise<{ version: string }> }) {
  const { version } = await params;
  return (
    <main className="mx-auto flex max-w-[40rem] flex-col gap-3 p-6">
      <h1 className="type-page">Synthetic terms placeholder</h1>
      <p className="type-body">Not legal text. Test fixture for the synthetic version “{version}”.</p>
      <p className="type-body" lang="tr">Yasal metin değildir. Sentetik sürüm için test sayfasıdır.</p>
    </main>
  );
}
