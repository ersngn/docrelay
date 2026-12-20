"use client";

import { useMemo } from "react";

import { qrModules } from "../../lib/account/authenticator.ts";

const QUIET_ZONE = 4;

/*
 * The authenticator QR code (I04-T02; design note I04 §5.13, D3, OD-I04-3): built in the browser from qrcode-generator's
 * module matrix and rendered as React SVG elements with attributes only. Never the library's createSvgTag, createImgTag
 * or createDataURL, never `dangerouslySetInnerHTML`, never a data: or blob: URL, and nothing leaves the page: the text
 * (the otpauth URI with the secret) exists only in the caller's component state. One path of unit squares keeps the DOM
 * small. Black on white with a quiet zone of four modules in every theme: scanners need that contrast, so the colours
 * are deliberately not theme tokens.
 */
export function QrCode({ text, label, size = 224 }: { text: string; label: string; size?: number }) {
  const path = useMemo(() => {
    const { size: modules, dark } = qrModules(text);
    let d = "";
    for (const [row, column] of dark) d += `M${column + QUIET_ZONE} ${row + QUIET_ZONE}h1v1h-1z`;
    return { d, extent: modules + QUIET_ZONE * 2 };
  }, [text]);

  return (
    <svg
      role="img"
      aria-label={label}
      width={size}
      height={size}
      viewBox={`0 0 ${path.extent} ${path.extent}`}
      shapeRendering="crispEdges"
      className="rounded-dr-md border border-dr-border"
      data-qr-code
    >
      <rect width={path.extent} height={path.extent} fill="#ffffff" />
      <path d={path.d} fill="#000000" />
    </svg>
  );
}
