# DocRelay Figma-to-code contract

Design file: https://www.figma.com/design/VjVePU52x4HyvX7rohWSNe

Approved artifacts:
- `docs/design/UI_Design_System.md` + `docs/design/tokens.json`, `tokens.css`, `tailwind.css`.
- `docs/design/UX_Screen_Spec.md`, IDs AUTH-01..04, BUS-01..20, REC-01..05, ADM-01..04.
- `docs/api/screen_traceability.csv` maps UX screens to API operations.

Selected design frame IDs:
- Business Dashboard BUS-01: `2:164`
- Collection Builder requirements BUS-03: `2:419`
- Collection Detail BUS-05: `2:638`
- Submission Review BUS-07: `2:883`
- Recipient portal checklist REC-02: `2:2384`
- Upload REC-03: `2:2422`
- Recipient summary REC-05: `2:2469`
- Admin overview ADM-01: `2:2503`

Implementation procedure:
1. Retrieve selected frame and variables via official Figma plugin remote MCP.
2. Confirm current Figma frame is approved; some wizard/detail frames are design drafts (v0.1) and need consistency checks.
3. Implement shared design tokens and UI primitives first; use Next.js TypeScript Tailwind v4.
4. Use UI/UX Pro Max for suggestions, not overriding token values, typography, component semantics or flows.
5. Run Impeccable and accessibility/unit/E2E tests, then compare screenshots with Figma.
6. Record deviations in PR; propose ADR/design change rather than silently modifying source of truth.
7. Agentation may collect locally selected visual feedback in DEV; use only synthetic non-sensitive data.

Do not assume Figma write privileges (seat/plan may restrict file editing). Read-only MCP is sufficient for implementation. Do not sync assets or screenshots with private customer information.

## Verified file coverage (read-only check, 2026-11-30, F05-T01)
Recorded as a design handoff gap; it does not change any approved design rule.
- The file has **one page**, `33 screens · DocRelay`, holding the 33 primary screens and 3 extra Collection Builder frames.
- The `02 Components` page and the other pages listed in `UI_Design_System.md` §08 (00 Cover … 08 Archive) do **not** exist yet.
- There are **no** Figma variables and **no** text styles. The only components are `Button / Primary` (`2:2`) and `Button / Secondary` (`2:4`): 40 px tall, radius 8, Inter 14/20 semibold.
- Status pills in sample screens use labels and colours outside the approved §06 dictionary (for example "In review" in amber, "Active" in green, no icon). Owner decision for F05-T01: §06 is authoritative, and the Figma pills are sample data.
- The Figma MCP Starter plan has a tool-call limit, which was reached during this check. Plan for it in later Figma-to-code work.
- Until a components page exists, `@docrelay/ui` is built from `UI_Design_System.md`, `tokens.json` and `UX_Screen_Spec.md`, using the Figma buttons and screens as visual references.
