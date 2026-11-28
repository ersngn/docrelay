# DocRelay Claude Code Starter Kit — v0.4 change log

**Released:** 2026-11-28

## Retained unchanged
- Previous 71-story/168-task core product backlog and `scripts/backlog.py` task selection.
- PRD, SAD, 63-table database references, OpenAPI v0.1, Figma/product design system and Claude Code/Figma/Superpowers/13-tool routing.
- F01 initial scaffold → MKT-01 marketing → B01/B02/B03 when dependencies merged; no live transactions until explicit gated release.

## Added / updated
- ADR-011 Paddle-first MoR strategy **accepted for sandbox design only**; TR TRY price overrides and global USD subject to country validation and commercial review.
- `docs/billing/`: provider architecture, API/DB gap review, Paddle sandbox work plan, founding program brief, webhook test matrix.
- `docs/compliance/`: Turkey/global tax and merchant considerations, human approval evidence handling, explicit pending gate manifest.
- `scripts/check_commercial_readiness.py` read-only status/check-leads/check-live (pending exits 2) and 5 unit tests.
- `docs/marketing/`: draft TR/EN Founding Customer waitlist copy; updated marketing PRD and MKT-01 restrictions; new MKT-05 and MKT-06 planning stories.
- `docs/backlog/commercial_workstream.csv`: separate overlay, not fed into original task selector.
- CLAUDE.md, marketing/data-boundary rules, getting-started docs and `.gitignore` updated.

## NOT done (do not claim)
- No Paddle account created, no vendor KYC performed, no live checkout or production keys, no company registration or 20/B tax ruling, no legal opinion, no deployed site, no actual paid beta.
- No new EF migrations, changed OpenAPI, deployed backend or frontend; this is the **configuration and requirements kit** only.

## Human review before any commercial go-live
The manifest records facts for project planning; a passing local script alone **never unlocks a provider transaction**. The actual backend must default to sandbox, and the production deployment must require protected environment approvals and secrets controlled outside this repository.
