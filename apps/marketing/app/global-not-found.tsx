import type { Metadata } from "next";
import { Inter } from "next/font/google";
import Link from "next/link";

import { Wordmark } from "../components/Logo";
import en from "../content/en.ts";
import tr from "../content/tr.ts";
import "./globals.css";

// Unmatched URLs (e.g. /de, /xx/yy) bypass both root layouts, so this page carries its own
// document, styles and bilingual copy (Next.js `experimental.globalNotFound`).
const inter = Inter({ subsets: ["latin", "latin-ext"], display: "swap", variable: "--font-inter" });

export const metadata: Metadata = {
  title: `${en.notFound.title} · ${tr.notFound.title}`,
  robots: { index: false, follow: false },
};

export default function GlobalNotFound() {
  return (
    <html lang="en" data-theme="light" className={inter.variable}>
      <body>
        <main id="main" className="mx-auto flex min-h-screen max-w-[40rem] flex-col justify-center gap-8 px-4 py-16">
          <Wordmark />
          <p className="text-sm font-semibold text-dr-primary tabular-nums">404</p>
          <div lang="tr">
            <h1 className="text-h2">{tr.notFound.title}</h1>
            <p className="mt-2 text-dr-muted">{tr.notFound.body}</p>
            <Link href="/tr" className="focus-ring mt-3 inline-flex min-h-11 items-center rounded-dr-sm font-semibold text-dr-link underline">{tr.notFound.back}</Link>
          </div>
          <div>
            <h2 className="text-h2">{en.notFound.title}</h2>
            <p className="mt-2 text-dr-muted">{en.notFound.body}</p>
            <Link href="/en" className="focus-ring mt-3 inline-flex min-h-11 items-center rounded-dr-sm font-semibold text-dr-link underline">{en.notFound.back}</Link>
          </div>
        </main>
      </body>
    </html>
  );
}
