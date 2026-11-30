import type { StorybookConfig } from "@storybook/nextjs-vite";

// Storybook for @docrelay/ui. Local only: binds to 127.0.0.1 (see package.json), never exposed
// publicly, synthetic data only. Telemetry is disabled (data-boundaries.md).
const config: StorybookConfig = {
  framework: { name: "@storybook/nextjs-vite", options: {} },
  stories: ["../src/**/*.stories.@(ts|tsx)"],
  addons: ["@storybook/addon-a11y", "@storybook/addon-vitest"],
  core: { disableTelemetry: true, disableWhatsNewNotifications: true },
  staticDirs: [],
};

export default config;
