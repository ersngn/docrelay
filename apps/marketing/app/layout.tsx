import type { Metadata } from "next";
import type { ReactNode } from "react";
import "./globals.css";

// Bilingual TR/EN pages, metadata and hreflang arrive with MKT-01.
export const metadata: Metadata = {
  title: "DocRelay (preview)",
  robots: { index: false, follow: false },
};

export default function RootLayout({ children }: Readonly<{ children: ReactNode }>) {
  return (
    <html lang="en">
      <body>{children}</body>
    </html>
  );
}
