import { locale as rootLocale } from "next/root-params";

import { ButtonLink } from "../../components/ButtonLink";
import { Container } from "../../components/Layout";
import { getDictionary } from "../../content/index.ts";
import { isLocale, pathFor } from "../../lib/routes.ts";

export default async function NotFound() {
  const value = await rootLocale();
  const locale = value && isLocale(value) ? value : "en";
  const dict = getDictionary(locale);
  return (
    <main id="main">
      <Container className="flex min-h-[70vh] flex-col items-start justify-center gap-5 py-20">
        <p className="text-sm font-semibold text-dr-primary tabular-nums">404</p>
        <h1 className="text-h1">{dict.notFound.title}</h1>
        <p className="text-lead text-dr-muted">{dict.notFound.body}</p>
        <ButtonLink href={pathFor(locale, "home")}>{dict.notFound.back}</ButtonLink>
      </Container>
    </main>
  );
}
