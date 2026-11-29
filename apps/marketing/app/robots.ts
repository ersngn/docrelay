import type { MetadataRoute } from "next";

import { robotsPolicy } from "../lib/seo.ts";

export default function robots(): MetadataRoute.Robots {
  return robotsPolicy();
}
