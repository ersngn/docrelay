import "@fontsource-variable/inter";
import "../src/styles.css";

import type { Decorator, Preview } from "@storybook/nextjs-vite";
import { docrelayViewports } from "./viewports";

type Locale = "tr" | "en";
type Theme = "light" | "dark";

/** Applies the toolbar theme and locale to <html> exactly as the apps do (data-theme, lang). */
const withThemeAndLocale: Decorator = (Story, context) => {
  const theme = (context.globals.theme ?? "light") as Theme;
  const locale = (context.globals.locale ?? "tr") as Locale;
  // Set synchronously so the first paint (and every screenshot) already uses the selected theme.
  document.documentElement.dataset.theme = theme;
  document.documentElement.lang = locale;
  return <Story />;
};

const preview: Preview = {
  decorators: [withThemeAndLocale],
  globalTypes: {
    theme: {
      description: "DocRelay semantic theme",
      toolbar: { title: "Theme", icon: "contrast", items: ["light", "dark"], dynamicTitle: true },
    },
    locale: {
      description: "UI language",
      toolbar: { title: "Locale", icon: "globe", items: [{ value: "tr", title: "Türkçe" }, { value: "en", title: "English" }], dynamicTitle: true },
    },
  },
  initialGlobals: { theme: "light", locale: "tr" },
  parameters: {
    layout: "padded",
    viewport: { options: docrelayViewports },
    // Every story is an accessibility test: axe violations fail `test:stories` and CI.
    a11y: { test: "error", options: { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] } } },
    controls: { matchers: { color: /(background|color)$/i, date: /Date$/i } },
  },
};

export default preview;
