// Results and their rendering. Everything printed goes through sanitize().

export const pass = (label, detail) => ({ label, status: "PASS", detail });
export const warn = (label, detail, fix) => ({ label, status: "WARN", detail, fix });
export const fail = (label, detail, fix) => ({ label, status: "FAIL", detail, fix });

/** Second line of defence: checks already avoid sensitive values. Also stops terminal control sequences. */
export function sanitize(text, home) {
  let out = String(text).replace(/[\r\n\t]+/g, " ").replace(/[\u0000-\u001f\u007f-\u009f\u061c\u200b-\u200f\u2028-\u202e\u2066-\u2069]/g, "");
  if (home && home !== "/") out = out.replaceAll(home, "~");
  return out
    .replace(/:\/\/[^\s/@]+@/g, "://***@")
    .replace(/\b(password|pwd|passwd|secret|token|api[-_]?key)\s*=\s*[^;\s]+/gi, "$1=***");
}

const count = (n, word) => `${n} ${word}${n === 1 ? "" : "s"}`;

export function render({ results, environment, home }) {
  const width = Math.max(...results.map((r) => r.label.length));
  const lines = ["DocRelay development environment doctor (read-only)", ""];
  for (const r of results) {
    lines.push(`${r.status}  ${r.label.padEnd(width)}  ${sanitize(r.detail, home)}`);
    if (r.fix) lines.push(`      Fix: ${sanitize(r.fix, home)}`);
  }
  const blocking = results.filter((r) => r.status === "FAIL");
  const warnings = results.filter((r) => r.status === "WARN").length;
  lines.push("", `Environment: ${environment}`);
  if (blocking.length > 0) {
    lines.push(`Result: NOT READY (${count(blocking.length, "blocking issue")}, ${count(warnings, "warning")})`);
    lines.push(`Blocking: ${[...new Set(blocking.map((r) => r.label))].join(", ")}`);
  } else {
    lines.push(warnings > 0 ? `Result: READY with ${count(warnings, "warning")}` : "Result: READY");
  }
  return `${lines.join("\n")}\n`;
}
