import qrcode from "qrcode-generator";

/*
 * Authenticator setup helpers (I04-T02; design note I04 §5.13, D3): the QR module matrix from qrcode-generator (the
 * component renders it as SVG elements; nothing here builds markup or URLs) and the setup key for manual entry. Both
 * work on the otpauth URI held in component state only; nothing is stored or logged.
 */
/** The dark modules of a QR code for `text` (error correction M, smallest fitting version), as [row, column] pairs. */
export function qrModules(text: string): { size: number; dark: [number, number][] } {
  const code = qrcode(0, "M");
  code.addData(text, "Byte");
  code.make();
  const size = code.getModuleCount();
  const dark: [number, number][] = [];
  for (let row = 0; row < size; row += 1) {
    for (let column = 0; column < size; column += 1) {
      if (code.isDark(row, column)) dark.push([row, column]);
    }
  }
  return { size, dark };
}

/** The authenticator secret of an otpauth URI, in groups of four for manual entry; null when the URI has none. */
export function setupKey(otpAuthUri: string): string | null {
  let secret: string | null;
  try {
    secret = new URL(otpAuthUri).searchParams.get("secret");
  } catch {
    return null;
  }
  return secret && /^[A-Z2-7]+=*$/i.test(secret) ? (secret.replace(/=+$/, "").toUpperCase().match(/.{1,4}/g) ?? []).join(" ") : null;
}
