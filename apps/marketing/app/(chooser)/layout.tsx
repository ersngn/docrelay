import type { Metadata } from "next";
import { Inter } from "next/font/google";
import type { ReactNode } from "react";

import { siteUrl } from "../../lib/seo.ts";
import "../globals.css";

const inter = Inter({ subsets: ["latin", "latin-ext"], display: "swap", variable: "--font-inter" });

// Root "/" is a neutral bilingual language chooser and the hreflang x-default target.
export const metadata: Metadata = {
  metadataBase: siteUrl(),
  title: "DocRelay: Türkçe / English",
  description: "Choose a language. Dil seçin.",
  alternates: { canonical: "/", languages: { tr: "/tr", en: "/en", "x-default": "/" } },
  robots: { index: false, follow: false },
};

export default function ChooserLayout({ children }: { children: ReactNode }) {
  return (
    <html lang="en" data-theme="light" className={inter.variable}>
      <body>{children}</body>
    </html>
  );
}
