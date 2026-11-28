#!/usr/bin/env python3
"""Read-only commercial readiness checklist. Advisory, NOT a technical live-payments enforcement control."""
import json
import sys
import argparse
from pathlib import Path
from datetime import datetime

DEFAULT = Path(__file__).resolve().parents[1] / 'docs/compliance/commercial_gates.json'
VALID_STATUS = {'pending', 'approved', 'blocked'}

def load(path):
    obj = json.loads(Path(path).read_text(encoding='utf-8'))
    if obj.get('schemaVersion') != 1:
        raise ValueError('Unsupported schemaVersion')
    if not isinstance(obj.get('groups'), dict) or not isinstance(obj.get('gates'), list):
        raise ValueError('Malformed gate manifest')
    by = {}
    for gate in obj['gates']:
        id = gate['id']
        if id in by: raise ValueError(f'Duplicate gate: {id}')
        if gate.get('status') not in VALID_STATUS: raise ValueError(f'Unknown gate status: {id}')
        if gate['status']=='approved':
            if not all(gate.get(key) for key in ['approvedBy','approvedAt','evidence']):
                raise ValueError(f'Approved gate missing reviewer/date/evidence: {id}')
            try: datetime.fromisoformat(gate['approvedAt'].replace('Z','+00:00'))
            except ValueError as e: raise ValueError(f'Invalid approvedAt: {id}') from e
        by[id]=gate
    for group,ids in obj['groups'].items():
        if not ids or len(ids)!=len(set(ids)): raise ValueError(f'Empty or repeated gates: {group}')
        if any(id not in by for id in ids): raise ValueError(f'Unknown gate in group {group}')
    return obj,by

def audit(path,group):
    obj,by=load(path)
    items=[by[id] for id in obj['groups'][group]]
    missing=[i for i in items if i['status']!='approved']
    return items,missing

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('action',choices=['status','check-leads','check-live'])
    p.add_argument('--file',default=str(DEFAULT))
    args=p.parse_args()
    try:
        obj,by=load(args.file)
        group={'check-leads':'leadCollection','check-live':'livePayments'}.get(args.action)
        if group is None:
            for g in obj['groups']:
                _,missing=audit(args.file,g)
                print(f'{g}: {len(obj["groups"][g])-len(missing)}/{len(obj["groups"][g])} approved')
            print('Advisory only; does not permit live payments or data collection.')
            return 0
        items,missing=audit(args.file,group)
        for i in items:
            mark='OK' if i['status']=='approved' else 'PENDING'
            print(f'{mark}: {i["id"]}')
        if missing:
            print(f'BLOCKED: {group} {len(missing)}/{len(items)} gates not approved; no real payments or leads.')
            return 2
        print('Checklist metadata complete; still requires independent deployment and human enforcement.')
        return 0
    except (OSError,ValueError,KeyError,TypeError,json.JSONDecodeError) as e:
        print(f'INVALID CONFIG: {e}', file=sys.stderr)
        return 3

if __name__=='__main__':
    sys.exit(main())
