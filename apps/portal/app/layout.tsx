import type { Metadata } from "next";
import type { ReactNode } from "react";
import "./globals.css";

// TR/EN routing (app/[locale]) and the UI shell arrive with F05.
export const metadata: Metadata = {
  title: "DocRelay Portal",
  robots: { index: false, follow: false },
};

export default function RootLayout({ children }: Readonly<{ children: ReactNode }>) {
  return (
    <html lang="en">
      <body>{children}</body>
    </html>
  );
}
