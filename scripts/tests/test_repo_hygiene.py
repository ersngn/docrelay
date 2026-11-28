import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'scripts/check_repo_hygiene.py'


class RepoHygieneTests(unittest.TestCase):
    def run_in_repo(self, files):
        """Creates a throwaway git repo with synthetic files, stages them and runs the guard."""
        with tempfile.TemporaryDirectory() as temp:
            repo = Path(temp)
            subprocess.run(['git', 'init', '-q', str(repo)], check=True)
            for name, content in files.items():
                path = repo / name
                path.parent.mkdir(parents=True, exist_ok=True)
                if isinstance(content, bytes):
                    path.write_bytes(content)
                else:
                    path.write_text(content, encoding='utf-8')
            subprocess.run(['git', '-C', str(repo), 'add', '-A', '-f'], check=True)
            return subprocess.run([sys.executable, '-I', str(SCRIPT), '--root', str(repo)],
                                  capture_output=True, text=True)

    def assertBlocked(self, files, needle):
        result = self.run_in_repo(files)
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn(needle, result.stdout)

    def test_clean_repository_passes(self):
        result = self.run_in_repo({'README.md': '# ok\n', 'config/billing.env.example': 'PADDLE_API_KEY=\n'})
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_current_repository_passes(self):
        result = subprocess.run([sys.executable, '-I', str(SCRIPT), '--root', str(ROOT)],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_env_file_is_blocked(self):
        self.assertBlocked({'.env': 'X=1\n'}, '.env')
        self.assertBlocked({'apps/portal/.env.local': 'X=1\n'}, '.env.local')

    def test_key_material_files_are_blocked(self):
        self.assertBlocked({'certs/server.pem': 'x'}, 'server.pem')
        self.assertBlocked({'secrets/token.txt': 'x'}, 'secrets/token.txt')

    def test_private_key_content_is_blocked(self):
        header = '-----BEGIN ' + 'RSA PRIVATE KEY-----'
        self.assertBlocked({'notes.txt': header + '\nabc\n'}, 'private key')

    def test_provider_tokens_are_blocked(self):
        self.assertBlocked({'a.cs': 'var k = "AKIA' + 'ABCDEFGHIJKLMNOP";'}, 'AWS access key')
        self.assertBlocked({'b.json': '{"t": "ghp_' + 'a' * 36 + '"}'}, 'GitHub token')
        self.assertBlocked({'c.env.example': 'PADDLE_API_KEY=pdl_live_' + 'apikey_' + 'x' * 20}, 'Paddle live key')

    def test_customer_document_types_are_blocked_outside_fixtures(self):
        self.assertBlocked({'uploads/passport.pdf': b'%PDF-1.7'}, 'passport.pdf')
        self.assertBlocked({'docs/invoice.xlsx': b'PK'}, 'invoice.xlsx')

    def test_reviewed_synthetic_fixtures_are_allowed(self):
        result = self.run_in_repo({'tests/fixtures/synthetic/sample.pdf': b'%PDF-1.7'})
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == '__main__':
    unittest.main()
