import type { Metadata } from "next";
import type { ReactNode } from "react";
import "../globals.css";

// Development scaffold root ("/"). Locale negotiation for "/" is F05-T03; the portal lives under app/[locale].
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
