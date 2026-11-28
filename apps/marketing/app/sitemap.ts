import type { MetadataRoute } from "next";

import { sitemapEntries } from "../lib/seo.ts";

// Ready for approval-time indexing; while robots.txt disallows everything it is informational only.
export default function sitemap(): MetadataRoute.Sitemap {
  return sitemapEntries();
}
