#!/usr/bin/env python3
"""Read-only dependency-aware backlog selection. No GitHub or network writes."""
import argparse, csv, json, sys
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
BASE = ROOT / 'docs/backlog'
GATES = {'G04','G05','G06'}
def read_csv(name):
    with (BASE/name).open(encoding='utf-8-sig',newline='') as f: return list(csv.DictReader(f))
def deps(row): return row['deps'].splitlines()
def load():
    rows=read_csv('stories.csv'); tasks=read_csv('technical_tasks.csv')
    progress=json.loads((BASE/'progress.json').read_text())
    by={r['id']:r for r in rows}
    assert len(by)==len(rows), 'duplicate story ID'
    assert len({r['id'] for r in tasks})==len(tasks), 'duplicate task ID'
    assert all(d in by for r in rows for d in deps(r)), 'unknown dependency'
    assert all(t['parent'] in by for t in tasks), 'unknown task parent'
    assert progress['schemaVersion']==1
    done=progress['completed']; blocked=progress['blocked']; approved=progress['ownerApprovedGates']
    assert isinstance(done,dict) and isinstance(blocked,dict) and isinstance(approved,list)
    assert set(done)|set(blocked)<=set(by), 'unknown progress ID'
    assert not set(done)&set(blocked), 'done and blocked overlap'
    assert set(approved)<=GATES, 'unknown owner gate'
    for id, evidence in done.items():
        assert all(d in done for d in deps(by[id])), f'{id} missing dependency evidence'
        assert id not in GATES or id in approved, f'{id} missing owner approval'
        assert isinstance(evidence,dict) and evidence.get('evidence'), f'{id} missing evidence path'
        path=(ROOT/evidence['evidence']).resolve()
        assert path.is_relative_to(ROOT/'docs/evidence') and path.is_file(), f'{id} evidence missing or outside evidence directory'
    visiting=set(); visited=set()
    def visit(id):
        assert id not in visiting, f'cycle at {id}'
        if id in visited:return
        visiting.add(id)
        for d in deps(by[id]):visit(d)
        visiting.remove(id);visited.add(id)
    for id in by:visit(id)
    return rows,tasks,progress,by

def eligible(r,p):
    id=r['id']; return (r['phase']=='MVP' and id not in p['completed'] and id not in p['blocked'] and all(d in p['completed'] for d in deps(r)) and (id not in GATES or id in p['ownerApprovedGates']))
def main():
    parser=argparse.ArgumentParser(description=__doc__)
    sub=parser.add_subparsers(dest='cmd',required=True)
    sub.add_parser('next'); sub.add_parser('validate')
    sh=sub.add_parser('show');sh.add_argument('id')
    args=parser.parse_args(); rows,tasks,p,by=load()
    if args.cmd=='validate':
        print(f'OK: {len(rows)} stories; {len(tasks)} technical tasks; {len(p["completed"])} completion records. Static validation only.');return
    def story(r):
        return {'id':r['id'],'title':r['title'],'phase':r['phase'],'eligibleMvp':eligible(r,p),'story':r['story'],'dependencies':deps(r),'missingDependencies':[d for d in deps(r) if d not in p['completed']],'ownerGate':r['id'] in GATES,'ownerGateApproved':r['id'] in p['ownerApprovedGates'],'blockedReason':p['blocked'].get(r['id']),'criteria':r['criteria'].splitlines(),'requirements':r['requirements'].splitlines(),'screens':r['screens'].splitlines(),'operations':r['operations'].splitlines(),'tests':r['tests'].splitlines(),'tasks':[t for t in tasks if t['parent']==r['id']]}
    if args.cmd=='show':
        id=args.id.upper()
        if id not in by:parser.error(f'unknown story {id}')
        print(json.dumps(story(by[id]),ensure_ascii=False,indent=2));return
    # CSV order preserves original sprint order; select earliest eligible, not merely next ID.
    ready=[r for r in rows if eligible(r,p)]
    if ready: print(json.dumps(story(ready[0]),ensure_ascii=False,indent=2))
    else: print(json.dumps({'status':'NO_READY_MVP','remaining':[{'id':r['id'],'missingDependencies':[d for d in deps(r) if d not in p['completed']],'ownerGatePending':r['id'] in GATES and r['id'] not in p['ownerApprovedGates'],'blockedReason':p['blocked'].get(r['id'])} for r in rows if r['phase']=='MVP' and r['id'] not in p['completed']]},ensure_ascii=False,indent=2))
if __name__=='__main__':
    try: main()
    except (AssertionError,ValueError,KeyError,OSError) as e: print(f'BACKLOG INVALID: {e}',file=sys.stderr);sys.exit(2)
