import copy
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT=Path(__file__).resolve().parents[2]
SCRIPT=ROOT/'scripts/check_commercial_readiness.py'
SOURCE=ROOT/'docs/compliance/commercial_gates.json'

class CommercialReadinessTests(unittest.TestCase):
    def run_check(self,action,manifest=None):
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/'gates.json'
            path.write_text(json.dumps(manifest or json.loads(SOURCE.read_text()),ensure_ascii=False),encoding='utf-8')
            return subprocess.run([sys.executable,str(SCRIPT),action,'--file',str(path)],capture_output=True,text=True)
    def test_default_blocks_leads(self):
        r=self.run_check('check-leads')
        self.assertEqual(r.returncode,2,r.stdout+r.stderr)
    def test_default_blocks_paid_checkout(self):
        r=self.run_check('check-live')
        self.assertEqual(r.returncode,2,r.stdout+r.stderr)
    def test_only_lead_approvals_do_not_unlock_payments(self):
        data=json.loads(SOURCE.read_text())
        for gate in data['gates']:
            if gate['id'] in data['groups']['leadCollection']:
                gate.update(status='approved',approvedBy='human owner',approvedAt='2026-11-28T10:00:00Z',evidence='redacted-review-id')
        self.assertEqual(self.run_check('check-leads',data).returncode,0)
        self.assertEqual(self.run_check('check-live',data).returncode,2)
    def test_approved_without_evidence_is_invalid(self):
        data=json.loads(SOURCE.read_text())
        data['gates'][0]['status']='approved'
        self.assertEqual(self.run_check('check-leads',data).returncode,3)
    def test_full_approval_still_not_runtime_authorization(self):
        data=json.loads(SOURCE.read_text())
        for gate in data['gates']:
            gate.update(status='approved',approvedBy='human owner',approvedAt='2026-11-28T10:00:00Z',evidence='redacted-review-id')
        r=self.run_check('check-live',data)
        self.assertEqual(r.returncode,0)
        self.assertIn('independent deployment',r.stdout)

if __name__=='__main__': unittest.main()
