import path from "node:path";
import { fileURLToPath } from "node:url";

import { storybookTest } from "@storybook/addon-vitest/vitest-plugin";
import { playwright } from "@vitest/browser-playwright";
import { defineConfig } from "vitest/config";

const dirname = path.dirname(fileURLToPath(import.meta.url));

// Runs every story as a test in headless Chromium, including the axe checks configured in
// .storybook/preview.tsx (a11y.test = "error").
export default defineConfig({
  // Pre-bundle the component dependencies up front: on a cold cache (always in CI) Vite would
  // otherwise discover them mid-run and reload the test page, failing every story in that file.
  optimizeDeps: {
    include: ["radix-ui", "lucide-react", "class-variance-authority", "clsx", "tailwind-merge", "storybook/test"],
  },
  test: {
    projects: [
      {
        extends: true,
        plugins: [storybookTest({ configDir: path.join(dirname, ".storybook") })],
        test: {
          name: "storybook",
          browser: {
            enabled: true,
            headless: true,
            provider: playwright(),
            instances: [{ browser: "chromium" }],
          },
        },
      },
    ],
  },
});
