# @docrelay/ui

The shared React component library for the Business, Recipient and Admin surfaces (F05-T01).

- **Styling:** only `@docrelay/design-tokens` (`dr-*` utilities); no hex values, no Tailwind palette, no shadcn variables (`test/token-guard.test.mjs`).
- **Behaviour and accessibility source:** `docs/design/UI_Design_System.md`. Status mappings follow §06 exactly.
- **Environment:** React 19, Next.js 16 compatible. Interactive components start with `"use client"`.
- **Strings:** every visible or announced string (labels, close buttons, viewport names) comes from the caller, so TR/EN comes from the app. The translation catalog is F05-T03.

## Setup in an app
```css
@import "@docrelay/ui/styles.css"; /* Tailwind + approved token theme + type-* utilities */
@import "@docrelay/ui/fonts.css";  /* Inter (Latin + Latin Ext) under the token family name */
```
`<html data-theme="light|dark" lang="tr|en">` selects the theme and language.

## Components (one export each)
| Import | Exports | Notes |
|---|---|---|
| `@docrelay/ui/button` | `Button`, `buttonVariants` | `intent` primary/secondary/ghost/danger · `size` sm/md/lg · `loading` (keeps label, focus and intent; aria-busy/aria-disabled) · `iconStart`/`iconEnd` · `disabled` (native, skipped by Tab) or `disabled` + `disabledReason` (stays focusable via `aria-disabled`, blocks mouse/Enter/Space and form submission, reason exposed as description + tooltip) · `asChild` (styles one child such as a link and forwards its events; the types reject `loading`, `disabled`, `disabledReason`, icons and `type` with `asChild`) |
| `@docrelay/ui/icon-button` | `IconButton` | required `label` (name + tooltip) · `icon` · `pressed` → aria-pressed · `intent` · `size` · `tooltip` · `disabled` + optional `disabledReason` (name stays the action, reason is the description; same focusable unavailable mode as Button) |
| `@docrelay/ui/link` | `Link` | `variant` inline/standalone · `external` + required `newTabLabel` · `asChild` (Next.js Link; not combinable with `external`). Any new-tab link, including a slotted child with its own `target="_blank"`, always keeps `rel` with `noopener noreferrer` |
| `@docrelay/ui/field` | `Field`, `FieldLabel`, `FieldHint`, `useFieldDescription` | render prop gets `id`, `aria-describedby` (error first, then hint), `aria-invalid`, `aria-required` |
| `@docrelay/ui/text-field` | `TextField` | `label` `hint` `error` `required` `readOnly` `disabled` · `size` md/lg + input attributes |
| `@docrelay/ui/textarea` | `Textarea` | same as TextField; min height 96 px |
| `@docrelay/ui/select` | `Select` | `options`, `placeholder`, controlled/uncontrolled; single choice (no search or multi, see PR) |
| `@docrelay/ui/checkbox` | `Checkbox` | `checked` / `defaultChecked`: boolean or `"indeterminate"` (aria-checked="mixed"; controlled and uncontrolled) · `hint` `error` `required` |
| `@docrelay/ui/radio-group` | `RadioGroup` | `legend` · `options` (with `description`, `disabled`) · `orientation` · `hint` `error` |
| `@docrelay/ui/switch` | `Switch` | immediate settings · `label` `description` |
| `@docrelay/ui/tabs` | `Tabs`, `TabList` (required `label`), `Tab`, `TabPanel` | only the tab list scrolls on narrow screens |
| `@docrelay/ui/breadcrumb` | `Breadcrumb` | required landmark `label` · `items` · `linkComponent` |
| `@docrelay/ui/skip-link` | `SkipLink` | `href="#id"`; moves focus to the target |
| `@docrelay/ui/dialog` | `Dialog`, `DialogTrigger`, `DialogClose`, `DialogContent` | `title` `description` required `closeLabel` `footer` · `size` sm 480 / md 640 |
| `@docrelay/ui/drawer` | `Drawer`, `DrawerTrigger`, `DrawerClose`, `DrawerContent` | `side` start/end/bottom |
| `@docrelay/ui/toast` | `ToastProvider` (required `label`), `ToastViewport` (required `label`), `Toast`, `TOAST_SUCCESS_DURATION_MS` | tones success/info only; critical errors use Banner |
| `@docrelay/ui/banner` | `Banner` | `tone` info/success/warning/error · `action` · `onDismiss` + `dismissLabel` · `live` |
| `@docrelay/ui/inline-error` | `InlineError` | icon + text · `live` for alerts after submit |
| `@docrelay/ui/skeleton` | `Skeleton` | `shape` text/block/circle; aria-hidden; no pulse with reduced motion |
| `@docrelay/ui/spinner` | `Spinner` | `label` (status) or `decorative` |
| `@docrelay/ui/loading-state` | `LoadingState` | one polite status (never busy); skeleton children go in a sibling `aria-busy` region. **Pattern:** put `aria-busy={loading}` on the region that receives the data and render `LoadingState` *next to* it, never inside it |
| `@docrelay/ui/empty-state` | `EmptyState` | `variant` first-use/no-results/no-access · `action` · `headingLevel` |
| `@docrelay/ui/error-state` | `ErrorState` | `variant` error/offline · `action` · `live` |
| `@docrelay/ui/badge` | `Badge` | `tone` + caller text + optional icon |
| `@docrelay/ui/status-badge` | `StatusBadge`, `OverdueBadge` | `{ kind: "collection" \| "requirement" \| "access", status, label }` |
| `@docrelay/ui/typography` | `Heading` (`level`, `variant` display/page/section), `Text` (`variant` body-lg/body/caption/label, `tone`) | also `type-*` CSS utilities |
| `@docrelay/ui/status` | `COLLECTION_STATUSES`, `REQUIREMENT_STATUSES`, `ACCESS_STATUSES`, `OVERDUE`, `statusDefinition`, types | approved TR labels via `approvedTrLabel` |

## Tests
See `docs/development/FRONTEND_TOOLING.md` (`test`, `test:stories`, `build-storybook`, `test:visual`).
