# Frontend dependency licences — production review notes

Inventory for the owner and legal review before any production distribution: hosting, container
images or shipped artifacts. It records **facts and obligations to review**; it is **not legal
advice** and draws no compliance conclusion (CLAUDE.md). Generated 2026-11-28 from
`pnpm licenses list --prod --json` and `pnpm licenses list --json` with the committed `pnpm-lock.yaml`.
On the same day, `pnpm audit` and `pnpm audit --prod` both reported "No known vulnerabilities found".

Regenerate whenever `pnpm-lock.yaml` changes, and before each release:
```sh
pnpm licenses list --prod        # runtime tree shipped with the Next.js apps
pnpm licenses list               # includes build/dev tooling
```

## Production (runtime) tree
These packages run in the deployed Next.js server or are bundled into client assets. Platform-specific
packages are listed for the machine that generated this list (darwin-arm64); a Linux container
installs the `linux-x64`/`linux-arm64` equivalents under the same licences.

| Licence | Packages | Obligations to review |
|---|---|---|
| MIT | next 16.4.6, react / react-dom 19.3.1, scheduler, styled-jsx, @next/env, @next/swc-*, postcss, nanoid, client-only, @img/colour, undici-types, @types/node (types only) | Keep the copyright and licence notice with copies or substantial portions (for example in a third-party notices file). |
| Apache-2.0 | sharp 0.35.6, @img/sharp-<platform>, @swc/helpers, detect-libc, baseline-browser-mapping | Keep the licence and any `NOTICE` file contents; state significant modifications; includes a patent licence and its termination clause. |
| ISC | picocolors, semver | Keep the notice (MIT-like). |
| BSD-3-Clause | source-map-js | Keep the notice; no endorsement using the authors' names. |
| 0BSD | tslib | No attribution requirement. |
| **CC-BY-4.0** | caniuse-lite (browser-support **data**) | Attribution to the data source is required when redistributed. Usually satisfied by a third-party notices entry. |
| **LGPL-3.0-or-later** | @img/sharp-libvips-<platform> 1.3.5 (native libvips binary used by sharp, Next.js's optional image optimiser) | Copyleft for the library itself. When distributing it, provide the licence text and the library's corresponding source (or a written offer), keep it replaceable/relinkable, and don't forbid reverse engineering for debugging those modifications. **Review item:** decide whether production images distribute libvips (for example a self-built container) or whether image optimisation is disabled or provided by the host. |

## `@docrelay/ui` runtime additions (F05-T01, 2026-11-30)
`pnpm licenses list --prod --filter @docrelay/ui`: MIT (radix-ui 1.8.1 and its `@radix-ui/*`,
`@floating-ui/*`, `aria-hidden`, `react-remove-scroll*`, `react-style-singleton`, `use-callback-ref`,
`use-sidecar`, `detect-node-es`, `get-nonce` tree, clsx, tailwind-merge), Apache-2.0
(class-variance-authority 0.7.1), ISC (lucide-react 1.84.0), 0BSD (tslib), OFL-1.1
(@fontsource-variable/inter 5.3.0, the Inter font files served by the apps). No new copyleft licence.
`pnpm audit --prod` on the same day: "No known vulnerabilities found".

## Fonts shipped to browsers (MKT-01)
| Licence | Asset | Obligation |
|---|---|---|
| SIL OFL-1.1 | Inter (latin + latin-ext subsets), downloaded at **build** time by `next/font/google` and self-hosted from `/_next/static/media`; visitors' browsers never contact Google | Bundling/embedding in web pages is allowed; the font may not be sold by itself, and Reserved Font Names apply to modified versions. Include the OFL text in third-party notices. Note: the build needs network access to Google Fonts. |

## Build/dev-only tooling (not in the runtime bundle)
These are used to lint, type-check or compile CSS and are not shipped to users. Distribution
obligations generally apply only if the tooling itself is redistributed, for example in a dev
container image published to others.

| Licence | Packages | Note |
|---|---|---|
| MPL-2.0 | lightningcss (+ platform binary), used by Tailwind CSS 4 at build time; axe-core, used by `eslint-config-next`'s accessibility rules and (MKT-01) as a direct devDependency of `apps/marketing` for browser accessibility checks; it is injected into the test browser only, never bundled | File-level copyleft. Modified MPL files must be published under MPL; unmodified use at build time creates no obligation on DocRelay source. |
| Python-2.0 | argparse (ESLint dependency) | Permissive; keep the notice if redistributed. |
| Apache-2.0 | @playwright/test / playwright-core 1.65.1 (MKT-01 browser smoke tests in `apps/marketing`; browsers are downloaded to the developer cache, not committed) | Permissive; keep the notice if redistributed. |
| BlueOak-1.0.0 | minimatch, graceful-fs, @isaacs/nonrecursive-glob-match | Permissive. |
| CC0-1.0 | language-subtag-registry | Public-domain dedication. |
| MIT / Apache-2.0 / ISC / BSD-2-Clause / BSD-3-Clause | all remaining tooling packages | Permissive. |

## Actions before production (owner and legal)
1. Decide how third-party notices ship with the apps, for example a generated `THIRD-PARTY-NOTICES`
   file in each deployment artifact, and add a CI step to generate it.
2. Resolve the libvips (LGPL) review item before building or publishing container images.
3. Re-run this inventory when dependencies change. Any new copyleft licence (GPL, AGPL, LGPL, MPL,
   EPL, SSPL) or source-available licence in the **production** tree needs review before merge.
4. The .NET side currently ships only Microsoft first-party packages (MIT). xUnit (Apache-2.0) and
   Mvc.Testing are test-only. Re-check when F02+ adds packages.
