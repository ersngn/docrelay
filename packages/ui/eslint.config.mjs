import { defineConfig, globalIgnores } from "eslint/config";
import nextVitals from "eslint-config-next/core-web-vitals";
import nextTs from "eslint-config-next/typescript";

export default defineConfig([
  ...nextVitals,
  ...nextTs,
  {
    settings: { next: { rootDir: "." } },
    rules: { "@next/next/no-html-link-for-pages": "off" },
  },
  globalIgnores(["storybook-static/**", "test-results/**", "playwright-report/**"]),
]);
