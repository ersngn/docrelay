#!/usr/bin/env python3
"""Read-only, dependency- and plan-driven backlog selection (BACKLOG-REPLAN-01). No GitHub or network writes.

next / show  read every input from ONE resolved commit of the default branch (refs/remotes/origin/main): an unmerged
             plan or completion record never counts. They fail closed (exit 2) on any invalid input. Run
             `git fetch origin main` first; the ref is only as fresh as the last fetch. $DEFAULT_BRANCH_REF (a full
             refs/remotes/... name, honoured only with BACKLOG_SELECTOR_TEST=1) exists for tests only; its output is
             labelled "override-ref".
validate     checks the candidate tree (the working tree: CI and PRs), so a plan or completion PR can be validated before
             it is active.
See docs/backlog/EXECUTION_PLAN.md and docs/evidence/BACKLOG-REPLAN-01.md §8.
"""
import argparse
import dataclasses
import json
import os
import sys

import check_dependency_plan as cdp
import execution_plan as ep

GATES = set(ep.HUMAN_GATES)


def deps(row):
    return row['deps'].splitlines()


def check_integrity(state):
    """The baseline CSV integrity rules of the original selector (kept), applied to the given source's records."""
    def require(condition, message='invalid backlog records'):
        if not condition:  # explicit: the checks hold under `python3 -O` too
            raise ValueError(message)

    rows, tasks, progress = state.stories, state.tasks, state.progress
    by = {r['id']: r for r in rows}
    require(len(by) == len(rows), 'duplicate story ID')
    require(len({r['id'] for r in tasks}) == len(tasks), 'duplicate task ID')
    require(all(d in by for r in rows for d in deps(r)), 'unknown dependency')
    require(all(t['parent'] in by for t in tasks), 'unknown task parent')
    require(progress.get('schemaVersion') == 1, 'progress.json schemaVersion must be 1')
    done = progress['completed']; blocked = progress['blocked']; approved = progress['ownerApprovedGates']
    require(isinstance(done, dict) and isinstance(blocked, dict) and isinstance(approved, list))
    require(set(done) | set(blocked) <= set(by), 'unknown progress ID')
    require(not set(done) & set(blocked), 'done and blocked overlap')
    require(set(approved) <= GATES, 'unknown owner gate')
    for id, evidence in done.items():
        require(all(d in done for d in deps(by[id])), f'{id} missing dependency evidence')
        require(id not in GATES or id in approved, f'{id} missing owner approval')
        require(isinstance(evidence, dict) and evidence.get('evidence'), f'{id} missing evidence path')
        require(cdp.evidence_text(evidence['evidence'], state.src) is not None, f'{id} evidence missing or outside evidence directory')
    visiting = set(); visited = set()

    def visit(id):
        require(id not in visiting, f'cycle at {id}')
        if id in visited:
            return
        visiting.add(id)
        for d in deps(by[id]):
            visit(d)
        visiting.remove(id); visited.add(id)
    for id in by:
        visit(id)
    return by


def load(src, is_merged=None):
    state = cdp.resolve_state(src, is_merged)
    state.src = src
    state.tasks = cdp.read_csv('technical_tasks.csv', src)
    by = check_integrity(state)
    if state.errors:
        raise ValueError('; '.join(state.errors))
    plan = ep.load_plan(src)
    return state, by, plan


def technical(item, state):
    open_deps = sorted(d for d in state.graph.get(item, ()) if d not in state.complete)
    gates = ep.gates_of(state)
    return [{'id': d, 'class': 'gate' if d in gates else 'hard', 'state': 'open'} for d in open_deps]


def story_json(r, state, by):
    """The original story fields; dependencies and eligibility now use the amended graph and the source's records."""
    id = r['id']; p = state.progress
    missing = [d['id'] for d in technical(id, state)]
    eligible = (r['phase'] == 'MVP' and id not in state.complete and id not in p['blocked'] and not missing
                and (id not in GATES or id in p['ownerApprovedGates']))
    return {'id': id, 'title': r['title'], 'phase': r['phase'], 'eligibleMvp': eligible, 'story': r['story'],
            'dependencies': sorted(state.graph.get(id, ())), 'missingDependencies': missing, 'ownerGate': id in GATES,
            'ownerGateApproved': id in p['ownerApprovedGates'], 'blockedReason': p['blocked'].get(id),
            'criteria': r['criteria'].splitlines(), 'requirements': r['requirements'].splitlines(),
            'screens': r['screens'].splitlines(), 'operations': r['operations'].splitlines(), 'tests': r['tests'].splitlines(),
            'tasks': [t for t in state.tasks if t['parent'] == id]}


def item_json(id, state, by):
    if id in by:
        return story_json(by[id], state, by)
    a = {x['id']: x for x in state.amendments if x['kind'] in ('new_item', 'owner_gate')}[id]
    kind = 'amendment_item' if a['kind'] == 'new_item' else 'gate'
    return {'id': id, 'title': a['title'], 'kind': kind, 'parent': a['target'] or None, 'amendmentStatus': a['status'],
            'decision': a['decision'], 'notes': a['notes'], 'complete': id in state.complete,
            'dependencies': sorted(state.graph.get(id, ())), 'missingDependencies': [d['id'] for d in technical(id, state)],
            'criteria': [], 'tasks': []}


def selection(src, is_merged=None):
    state, by, plan = load(src, is_merged)
    errors, notices = ep.validate_plan(plan, state, src, require_active=True)
    if errors:
        raise ValueError('; '.join(errors))
    result, deferred = ep.evaluate(plan, state, src)
    return state, by, plan, result, deferred, notices


def default_source():
    override = os.environ.get('DEFAULT_BRANCH_REF')
    if override is not None and os.environ.get('BACKLOG_SELECTOR_TEST') != '1':
        raise ep.SourceError('DEFAULT_BRANCH_REF is for tests only (set BACKLOG_SELECTOR_TEST=1 in a test); '
                             'real selection always reads refs/remotes/origin/main')
    return ep.GitRefSource(override if override is not None else ep.DEFAULT_REF)


def cmd_next(src, is_merged=None):
    state, by, plan, result, deferred, notices = selection(src, is_merged)
    common = {'source': src.describe(), 'planRevision': plan['revision'], 'deferred': ep.deferred_list(deferred)}
    if result['status'] == 'NEXT':
        id = result['id']; ms = ep.milestone_of(plan)
        out = {'status': 'NEXT'} | item_json(id, state, by)
        out['selection'] = common | {'milestone': ms[id], 'priority': ep.plan_order(plan).index(id) + 1}
        return out
    return result | common


def stop_gates_ahead(id, plan, state):
    """Open hard-stop gates guarding an entry before `id`: an order override can never move `id` past one (OR-6)."""
    order = ep.plan_order(plan); policy = plan.get('gatePolicy', {}); gates = ep.gates_of(state)
    approved = set(state.progress['ownerApprovedGates'])
    found = []
    for entry in order[:order.index(id)] if id in order else []:
        if entry in state.complete:
            continue
        guards = [g for g in sorted(state.graph.get(entry, ())) if g in gates and g not in state.complete]
        if entry in ep.HUMAN_GATES and entry not in approved:
            guards.append(entry)
        for g in guards:
            if not policy.get(g, {}).get('independentProgress', False) and (g, entry) not in found:
                found.append((g, entry))
    return found


def when_reached(id, plan, state, src):
    """The selector's result for `id` if every earlier plan entry were complete: an order override may only bring an
    item forward that the selector itself would select at its turn (its own blocker or hold, an authorization, a gate)."""
    order = ep.plan_order(plan)
    if id not in order or id in state.complete:
        return None
    simulated = dataclasses.replace(state, complete=set(state.complete) | set(order[:order.index(id)]))
    reached, _ = ep.evaluate(plan, simulated, src)
    return None if reached == {'status': 'NEXT', 'id': id} else reached


def reasons_for(id, plan, state, result, deferred):
    """Why `id` is not the selection; each reason says whether an owner instruction may override it (only 'order',
    and only while the queue is running and no hard-stop gate lies ahead)."""
    next_id = result.get('id') if result['status'] == 'NEXT' else None
    reasons = []
    for d in technical(id, state):
        reasons.append({'class': d['class'], 'item': d['id'], 'overridable': False})
    order = ep.plan_order(plan)
    if id in order:
        for d in sorted(ep.constraint_edges(plan, order).get(id, ())):
            if d not in state.complete:
                reasons.append({'class': 'constraint', 'item': d, 'overridable': False})
    if id in deferred:
        reasons.append({'class': 'deferred', 'detail': deferred[id], 'overridable': False})
    if id in state.progress['blocked']:
        reasons.append({'class': 'blocked', 'detail': state.progress['blocked'][id], 'overridable': False})
    if id in GATES and id not in state.progress['ownerApprovedGates']:
        reasons.append({'class': 'gate', 'item': id, 'overridable': False})
    items = ep.new_items_of(state)
    if id in items and items[id]['status'] != ep.SELECTABLE_STATUS:
        reasons.append({'class': 'authorization', 'item': id, 'overridable': False})
    if id in state.complete:
        reasons.append({'class': 'complete', 'overridable': False})
    if id not in order and id not in state.complete:
        reasons.append({'class': 'not-planned', 'overridable': False})
    if id in order and id not in state.complete:
        blockers = {b['item']: b for b in plan.get('blockers', [])}
        if id in blockers and not ep._blocker_released(blockers[id], state, state.src):
            reasons.append({'class': 'blocker', 'item': id, 'release': blockers[id]['release']['type'], 'overridable': False})
        for gate, at in stop_gates_ahead(id, plan, state):
            reasons.append({'class': 'gate-ahead', 'item': gate, 'at': at, 'overridable': False})
        for entry in order[:order.index(id)]:  # a hold that stops the queue before `id` is reached
            if entry in state.complete:
                continue
            held = entry in blockers and not blockers[entry]['independentProgress'] and not ep._blocker_released(blockers[entry], state, state.src)
            stopped = entry in state.progress['blocked'] and not plan.get('progressBlocked', {}).get('independentProgress', False)
            unauthorized = entry in items and items[entry]['status'] != ep.SELECTABLE_STATUS
            if held or stopped or unauthorized:
                reasons.append({'class': 'hold-ahead', 'at': entry, 'overridable': False})
        reached = when_reached(id, plan, state, state.src)
        if reached is not None:
            reasons.append({'class': 'when-reached', 'result': reached['status'],
                            'detail': reached.get('checkpoint') or reached.get('reasons') or reached.get('id'), 'overridable': False})
        if result['status'] in ('CHECKPOINT', 'BLOCKED'):
            stop = result.get('checkpoint') or {}
            at = stop.get('item') or result.get('item') or 'every remaining entry is deferred'
            reasons.append({'class': 'queue-stopped', 'status': result['status'], 'at': at, 'overridable': False})
    if not reasons and id != next_id and next_id:
        reasons.append({'class': 'order', 'detail': f'the plan selects {next_id} first', 'overridable': 'order' in ep.OVERRIDABLE})
    return reasons


def cmd_show(src, id, is_merged=None):
    state, by, plan, result, deferred, notices = selection(src, is_merged)
    known = set(by) | {a['id'] for a in state.amendments if a['kind'] in ('new_item', 'owner_gate')}
    if id not in known:
        raise KeyError(f'unknown item {id}')
    out = item_json(id, state, by)
    next_id = result.get('id') if result['status'] == 'NEXT' else None
    order = ep.plan_order(plan)
    open_deps = technical(id, state)
    out['technical'] = {'eligible': id not in state.complete and not open_deps, 'openPrerequisites': open_deps}
    out['plan'] = {'inPlan': id in order, 'milestone': ep.milestone_of(plan).get(id),
                   'priority': order.index(id) + 1 if id in order else None, 'selectable': id == next_id,
                   'reasons': [] if id == next_id else reasons_for(id, plan, state, result, deferred),
                   'currentSelection': {'status': 'NEXT', 'id': next_id} if next_id else result}
    out['source'] = src.describe()
    return out


def cmd_validate(src=None, is_merged=None):
    src = src or cdp.DEFAULT_SOURCE
    state, by, plan = load(src, is_merged)
    errors, notices = ep.validate_plan(plan, state, src, require_active=False)
    if errors:
        raise ValueError('; '.join(errors))
    lines = [f'NOTICE: {notice}' for notice in notices]
    lines.append(f'OK: {len(state.stories)} stories; {len(state.tasks)} technical tasks; {len(state.progress["completed"])} '
                 f'completion records; plan revision {plan["revision"]} ({plan["status"]}), {len(ep.plan_order(plan))} entries. '
                 'Candidate-tree validation only; active selection reads the default branch.')
    return lines


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest='cmd', required=True)
    sub.add_parser('next'); sub.add_parser('validate')
    sh = sub.add_parser('show'); sh.add_argument('id')
    args = parser.parse_args()
    if args.cmd == 'validate':
        print('\n'.join(cmd_validate())); return
    src = default_source()
    if args.cmd == 'next':
        print(json.dumps(cmd_next(src), ensure_ascii=False, indent=2))
    else:
        print(json.dumps(cmd_show(src, args.id.upper()), ensure_ascii=False, indent=2))


if __name__ == '__main__':
    try:
        main()
    except (AssertionError, ValueError, KeyError, TypeError, AttributeError, OSError, UnicodeError, ep.SourceError) as e:
        print(f'BACKLOG INVALID: {e}', file=sys.stderr); sys.exit(2)
