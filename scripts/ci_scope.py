#!/usr/bin/env python3
"""Change-aware CI scope classification (CI-OPT-01, docs/development/CI_EXECUTION_POLICY.md).

Decides which CI scopes a change needs: ``backend``, ``frontend`` and ``contract``. The lightweight repository
checks (hygiene, backlog, dependency plan, script tests, generated-resource drift) always run and need no scope.

Rules are explicit and ordered; the first matching rule wins. A path that matches no rule is unknown, and an unknown
path, an unresolvable comparison range or an empty diff selects every scope (conservative fallback, with the reason
in the output): uncertainty never skips a required check. Invalid workflow inputs fail the classification (exit 2).

Git is invoked without a shell, with NUL-separated output, so file names are never interpreted.

Usage (GitHub Actions):
  python3 scripts/ci_scope.py --event "$EVENT" --mode "$MODE" --visual-mode "$VISUAL_MODE" --visual-grep "$GREP" \
      [--before SHA] [--pr-head SHA] [--pr-base SHA] --github-output "$GITHUB_OUTPUT" --summary "$GITHUB_STEP_SUMMARY"
Locally:
  python3 scripts/ci_scope.py --event workflow_dispatch --mode auto          # compares HEAD with origin/main
  python3 scripts/ci_scope.py --classify src/Foo.cs docs/README.md          # classify paths only
"""

from __future__ import annotations

import argparse
import fnmatch
import json
import subprocess
import sys
from dataclasses import dataclass, field

BACKEND, FRONTEND, CONTRACT = "backend", "frontend", "contract"
ALL = frozenset({BACKEND, FRONTEND, CONTRACT})
NONE: frozenset[str] = frozenset()
MODES = ("auto", "backend", "frontend", "contract", "full")
ZERO_SHA = "0" * 40

# (patterns, scopes, reason). fnmatch: "*" also matches "/", so "src/*" covers the whole tree. Order matters.
RULES: list[tuple[tuple[str, ...], frozenset[str], str]] = [
    # --- CI orchestration: shared by every scope, classified conservatively.
    ((".github/workflows/*", "scripts/ci_scope.py", "scripts/ci_gate.py"), ALL, "CI orchestration or classification logic"),
    # --- Contract inputs and implementation.
    (("docs/api/openapi.yaml",), ALL, "OpenAPI contract: contract check, backend route test, frontend api-types and ui"),
    (("docs/api/compatibility-exceptions/*",), frozenset({CONTRACT}), "API compatibility exception manifest"),
    (("scripts/check_openapi_breaking.sh", "scripts/openapi_compat_exceptions.py", "scripts/openapi_exception_controls.py"),
     frozenset({CONTRACT}), "OpenAPI compatibility check implementation"),
    # --- Executable inputs that live under docs/.
    (("docs/api/error_catalog.json",), frozenset({BACKEND}), "error catalog: backend problem catalog and resource tests"),
    (("docs/architecture/storage-remote-validation-matrix.md",), frozenset({BACKEND}), "read by the D01 storage harness tests"),
    (("docs/development/RAW_SQL_INVENTORY.md",), frozenset({BACKEND}), "read by the raw-SQL architecture test"),
    (("docs/api/endpoint_catalog.csv",), frozenset({BACKEND}),
     "read by the CT-1 test (U01): every operation's module equals openapi.yaml x-module"),
    (("docs/api/API_Specification.md",), frozenset({BACKEND}),
     "read by the entitlement-dimension drift test (ENT-00 ARCH-E4: gated operations must equal EntitlementDimension)"),
    (("docs/design/tokens.json", "docs/design/tokens.css", "docs/design/tailwind.css"), frozenset({FRONTEND}),
     "canonical design tokens: design-tokens drift test"),
    # --- Shared Node toolchain: the frontend, and the backend browser tests (pinned Playwright via pnpm).
    (("package.json", "pnpm-lock.yaml", "pnpm-workspace.yaml", ".npmrc", ".nvmrc",
      "packages/ui/package.json", "packages/api-types/package.json", "packages/design-tokens/package.json",
      "apps/portal/package.json"),
     frozenset({BACKEND, FRONTEND}), "Node toolchain or a package manifest installed by the backend browser tests"),
    ((".gitattributes",), frozenset({BACKEND}), "checkout normalization of the hash-pinned migration SQL"),
    # --- Backend.
    (("DocRelay.slnx", "global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
      "NuGet.config", "nuget.config", ".config/dotnet-tools.json", ".editorconfig"), frozenset({BACKEND}),
     ".NET solution, SDK, build, package or analyzer configuration"),
    (("infra/docker/compose.yaml", "infra/db/bootstrap-roles.sql"), frozenset({BACKEND, FRONTEND}),
     "database configuration and role bootstrap; also used and tested by packages/dev-env (DEVX-01-T02)"),
    (("infra/db/*", "infra/docker/*"), frozenset({BACKEND}), "database bootstrap or local database configuration"),
    (("src/*.md",), NONE, "documentation inside a source directory"),
    (("src/*",), frozenset({BACKEND}), "backend source"),
    (("tests/fixtures/synthetic/ui-visual/*",), frozenset({FRONTEND}), "UI visual regression baselines"),
    (("tests/*.md",), NONE, "documentation inside a test directory"),
    (("tests/*",), frozenset({BACKEND}), "backend tests, harnesses and fixtures"),
    # --- Frontend.
    (("apps/*.md", "packages/*.md"), NONE, "documentation inside a frontend directory"),
    (("apps/*", "packages/*"), frozenset({FRONTEND}), "frontend application or package"),
    # --- Documentation and repository metadata (no build or test input; the hygiene checks still run).
    (("docs/*.md", "docs/*.svg", "docs/*.png", "docs/*.jpg", "docs/*.pdf", "docs/*.txt"), NONE, "documentation"),
    (("docs/api/permission_matrix.json", "docs/api/screen_traceability.csv",
      "docs/api/Core_Contracts.cs", "docs/database/*", "docs/backlog/*", "docs/compliance/*", "docs/integrations/*",
      "docs/evidence/*"), NONE,
     "reference documentation, evidence or backlog/compliance data (validated by the always-on repository checks)"),
    (("*.md", ".claude/*", "config/*", ".github/CODEOWNERS", ".github/pull_request_template.md",
      ".github/dependabot.yml", ".mcp.json", "MANIFEST_v0.4.json", ".gitignore"), NONE,
     "documentation, agent configuration or repository metadata"),
    (("scripts/*",), NONE, "repository script (covered by the always-on script tests)"),
]


def classify_path(path: str) -> tuple[frozenset[str], str, bool]:
    """Scopes for one path, the reason, and whether a rule matched (False = unknown, conservative)."""
    for patterns, scopes, reason in RULES:
        if any(fnmatch.fnmatchcase(path, pattern) for pattern in patterns):
            return scopes, reason, True
    return ALL, "unclassified path: every scope runs (conservative)", False


@dataclass
class Classification:
    status: str  # classified | fallback | manual | candidates
    scopes: set[str] = field(default_factory=set)
    candidates: bool = False
    range: str = ""
    # The revision the contract job compares docs/api/openapi.yaml against (always distinct from the candidate).
    contract_base: str = ""
    contract_base_status: str = "not-applicable"  # resolved | unresolved | not-applicable (candidate rendering)
    reasons: list[dict[str, object]] = field(default_factory=list)
    notes: list[str] = field(default_factory=list)

    def outputs(self) -> dict[str, str]:
        return {
            BACKEND: str(BACKEND in self.scopes).lower(),
            FRONTEND: str(FRONTEND in self.scopes).lower(),
            CONTRACT: str(CONTRACT in self.scopes).lower(),
            "candidates": str(self.candidates).lower(),
            "status": self.status,
            "range": self.range,
            "contract_base": self.contract_base,
            "contract_base_status": self.contract_base_status,
            "reasons": json.dumps({"notes": self.notes, "paths": self.reasons[:200]}, separators=(",", ":")),
        }


def classify_paths(paths: list[str]) -> Classification:
    result = Classification(status="classified")
    for path in sorted(set(paths)):
        scopes, reason, known = classify_path(path)
        result.scopes |= scopes
        result.reasons.append({"path": path, "scopes": sorted(scopes), "reason": reason})
        if not known:
            result.status = "fallback"
            result.notes.append(f"unclassified path {path!r}: every scope runs")
    if not paths:
        result.status, result.scopes = "fallback", set(ALL)
        result.notes.append("empty diff: not treated as documentation-only; every scope runs")
    return result


# ---------------------------------------------------------------- git ranges

def git(*args: str, cwd: str | None = None) -> str:
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout


def is_commit(rev: str, cwd: str | None = None) -> bool:
    if not rev or rev == ZERO_SHA:
        return False
    try:
        git("cat-file", "-e", f"{rev}^{{commit}}", cwd=cwd)
        return True
    except subprocess.CalledProcessError:
        return False


def changed_paths(base: str, head: str, cwd: str | None = None) -> list[str]:
    """Added, modified, deleted and renamed/copied paths between two commits (both sides of a rename)."""
    raw = git("diff", "--name-status", "-z", "-M", base, head, "--", cwd=cwd)
    fields = raw.split("\0")
    paths: list[str] = []
    i = 0
    while i < len(fields) and fields[i]:
        status = fields[i]
        if status[:1] in ("R", "C"):
            paths += [fields[i + 1], fields[i + 2]]
            i += 3
        else:
            paths.append(fields[i + 1])
            i += 2
    return paths


def resolve_range(event: str, before: str, pr_head: str, pr_base: str, cwd: str | None = None) -> tuple[str, str] | str:
    """(base, head) of the change under test, or a reason string when it cannot be determined reliably."""
    if not is_commit("HEAD", cwd):
        return "HEAD is not a commit"
    if event == "pull_request":
        # The tested revision is the PR merge commit: its first parent is the base tip it was merged onto, its second
        # parent the PR head. Its first-parent diff is the cumulative effect of every commit of the PR.
        parents = git("rev-list", "--parents", "-n", "1", "HEAD", cwd=cwd).split()[1:]
        if len(parents) == 2 and pr_head and parents[1] == pr_head:
            return parents[0], "HEAD"
        if is_commit(pr_head, cwd) and is_commit(pr_base, cwd) and git("rev-parse", "HEAD", cwd=cwd).strip() == pr_head:
            merge_base = git("merge-base", pr_base, pr_head, cwd=cwd).strip()
            return merge_base, "HEAD"
        return "the checked-out revision is neither the PR merge commit nor the PR head"
    if event == "push":
        if not is_commit(before, cwd):
            return f"push 'before' revision {before or '(empty)'} is missing or not a commit"
        return before, "HEAD"
    if event == "workflow_dispatch":
        if not is_commit("origin/main", cwd):
            return "origin/main is not available"
        merge_base = git("merge-base", "origin/main", "HEAD", cwd=cwd).strip()
        return merge_base, "HEAD"
    return f"unsupported event {event!r}"


def contract_baseline(event: str, before: str, pr_head: str, pr_base: str, cwd: str | None = None) -> tuple[str, str]:
    """(base SHA, explanation) for the OpenAPI compatibility check; an empty SHA means no trustworthy baseline.

    The same ranges as the scope classification: PR merge commit -> first parent (PR head checkout -> merge base);
    push -> before; manual run -> merge base with origin/main. A baseline equal to the candidate proves nothing, so it is
    never returned; on a manual run whose merge base is the candidate itself (a run on main), the candidate's first
    parent is the baseline: the change that commit introduced (earlier main commits are covered by their push runs).
    """
    try:
        resolved = resolve_range(event, before, pr_head, pr_base, cwd)
        if isinstance(resolved, str):
            return "", resolved
        head = git("rev-parse", "HEAD", cwd=cwd).strip()
        base = git("rev-parse", f"{resolved[0]}^{{commit}}", cwd=cwd).strip()
        if base == head and event == "workflow_dispatch":
            if not is_commit("HEAD^1", cwd):
                return "", "the candidate is the merge base with origin/main and has no parent"
            return (git("rev-parse", "HEAD^1", cwd=cwd).strip(),
                    "the candidate is already in origin/main (merge base = candidate): its first parent")
        if base == head:
            return "", "the baseline resolves to the candidate commit itself"
        return base, {"pull_request": "PR base the tested revision was merged onto",
                      "push": "push 'before' revision"}.get(event, "merge base with origin/main")
    except subprocess.CalledProcessError as error:
        command = " ".join(error.cmd[:2]) if isinstance(error.cmd, list) else "git"
        return "", f"{command} failed ({error.returncode})"


def classify(event: str, mode: str, visual_mode: str, visual_grep: str, before: str = "", pr_head: str = "",
             pr_base: str = "", cwd: str | None = None) -> Classification:
    """The classification for a CI run, with the contract baseline. Raises ValueError for invalid input combinations."""
    result = _select(event, mode, visual_mode, visual_grep, before, pr_head, pr_base, cwd)
    if result.status != "candidates":
        base, why = contract_baseline(event, before, pr_head, pr_base, cwd)
        result.contract_base, result.contract_base_status = base, ("resolved" if base else "unresolved")
        result.notes.append(f"contract baseline {base or 'UNRESOLVED'}: {why}"
                            + (" (the contract check fails instead of comparing)"
                               if not base and CONTRACT in result.scopes else ""))
    return result


def _select(event: str, mode: str, visual_mode: str, visual_grep: str, before: str, pr_head: str, pr_base: str,
            cwd: str | None) -> Classification:
    if mode not in MODES:
        raise ValueError(f"unsupported mode {mode!r}")
    if visual_mode not in ("compare", "candidates"):
        raise ValueError(f"unsupported visual_mode {visual_mode!r}")
    if event != "workflow_dispatch" and (mode != "auto" or visual_mode != "compare" or visual_grep):
        raise ValueError("scope, visual_mode and visual_grep are manual (workflow_dispatch) inputs only")
    if visual_grep and visual_mode != "candidates":
        raise ValueError("visual_grep applies only to visual_mode=candidates")
    if visual_mode == "candidates":
        if mode not in ("auto", "frontend"):
            raise ValueError("visual_mode=candidates renders UI baselines only; use scope auto or frontend")
        return Classification(status="candidates", candidates=True,
                              notes=["visual baseline candidates only: no merge-readiness evidence"])
    if mode == "full":
        return Classification(status="manual", scopes=set(ALL), notes=["manual full run: every scope"])
    if mode != "auto":
        return Classification(status="manual", scopes={mode},
                              notes=[f"manual {mode} run: not merge evidence for changes in other scopes"])

    try:
        resolved = resolve_range(event, before, pr_head, pr_base, cwd)
        if isinstance(resolved, str):
            return Classification(status="fallback", scopes=set(ALL), notes=[f"{resolved}: every scope runs (fail closed)"])
        base, head = resolved
        result = classify_paths(changed_paths(base, head, cwd))
        result.range = f"{base}..{git('rev-parse', head, cwd=cwd).strip()}"
        return result
    except subprocess.CalledProcessError as error:
        # e.g. unrelated histories (no merge base), an unreachable revision or a git failure: never guess a scope.
        command = " ".join(error.cmd[:2]) if isinstance(error.cmd, list) else "git"
        return Classification(status="fallback", scopes=set(ALL),
                              notes=[f"{command} failed ({error.returncode}): every scope runs (fail closed)"])


# ---------------------------------------------------------------- output

def _cell(text: str) -> str:
    """A file name rendered inertly in a Markdown table cell (no control characters, pipes or backticks)."""
    return "".join(ch if ch.isprintable() and ch not in "|`" else "?" for ch in text)


def summary(c: Classification) -> str:
    lines = ["## CI change classification", "",
             f"- **Status:** `{c.status}`" + (f" (range `{c.range}`)" if c.range else ""),
             f"- **Scopes:** {', '.join(sorted(c.scopes)) or 'none (documentation or repository metadata only)'}",
             f"- **Visual candidates:** {c.candidates}",
             f"- **Contract baseline:** `{c.contract_base_status}`" + (f" (`{c.contract_base}`)" if c.contract_base else "")]
    lines += [f"- {note}" for note in c.notes]
    if c.reasons:
        lines += ["", "| Path | Scopes | Reason |", "|---|---|---|"]
        lines += [f"| `{_cell(str(r['path']))}` | {', '.join(r['scopes']) or '—'} | {r['reason']} |" for r in c.reasons[:100]]
        if len(c.reasons) > 100:
            lines.append(f"| … {len(c.reasons) - 100} more | | |")
    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--event", default="workflow_dispatch")
    parser.add_argument("--mode", default="auto")
    parser.add_argument("--visual-mode", default="compare")
    parser.add_argument("--visual-grep", default="")
    parser.add_argument("--before", default="")
    parser.add_argument("--pr-head", default="")
    parser.add_argument("--pr-base", default="")
    parser.add_argument("--github-output")
    parser.add_argument("--summary")
    parser.add_argument("--classify", nargs="*", help="classify these paths only (no git)")
    args = parser.parse_args(argv)

    try:
        if args.classify is not None:
            result = classify_paths(args.classify)
        else:
            result = classify(args.event, args.mode or "auto", args.visual_mode or "compare", args.visual_grep,
                              args.before, args.pr_head, args.pr_base)
    except ValueError as error:
        print(f"::error title=CI classification failed::{error}")
        return 2

    if args.github_output:
        with open(args.github_output, "a", encoding="utf-8") as out:
            for key, value in result.outputs().items():
                out.write(f"{key}={value}\n")
    if args.summary:
        with open(args.summary, "a", encoding="utf-8") as out:
            out.write(summary(result))
    print(json.dumps(result.outputs(), indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
