import { Icon } from "../../components/Icon";
import { Wordmark } from "../../components/Logo";

const OPTIONS = [
  { href: "/tr", lang: "tr", name: "Türkçe", line: "Evrak peşinde koşmayı bırakın." },
  { href: "/en", lang: "en", name: "English", line: "Stop chasing documents." },
];

export default function LanguageChooser() {
  return (
    <main id="main" className="flex min-h-screen items-center justify-center px-4 py-16">
      <div className="w-full max-w-[32rem]">
        <Wordmark />
        <h1 className="mt-10 text-h2">
          <span lang="tr">Dil seçin</span> <span aria-hidden="true" className="text-dr-control">/</span> Choose a language
        </h1>
        <ul className="mt-8 space-y-3">
          {OPTIONS.map((o) => (
            <li key={o.lang}>
              <a
                href={o.href}
                hrefLang={o.lang}
                lang={o.lang}
                className="focus-ring group flex min-h-16 items-center justify-between gap-4 rounded-dr-lg border border-dr-border bg-dr-surface px-5 py-4 hover:border-dr-primary"
              >
                <span>
                  <span className="block text-lg font-semibold">{o.name}</span>
                  <span className="block text-sm text-dr-muted">{o.line}</span>
                </span>
                <Icon name="arrowRight" size={20} className="text-dr-primary" />
              </a>
            </li>
          ))}
        </ul>
        <p className="mt-8 text-sm text-dr-muted">
          <span lang="tr">Önizleme sitesi · geliştirme aşamasında.</span> Preview site · in development.
        </p>
      </div>
    </main>
  );
}
