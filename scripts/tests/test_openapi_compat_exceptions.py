import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import openapi_compat_exceptions as compat  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
LABEL = 'POST /things added the new required request property `label`'


def change(text, level=3, operation='POST', path='/things'):
    return {'id': 'x', 'text': text, 'level': level, 'operation': operation, 'path': path}


def manifest(**overrides):
    value = {
        'id': 'T', 'story': 'S', 'pullRequest': 1, 'approvedBy': 'owner', 'approvedOn': '2026-12-03', 'reason': 'r',
        'baseRef': 'b', 'baseSpecSha256': 'a' * 64, 'candidateSpecSha256': 'b' * 64, 'allowedErrors': [LABEL],
        'knownWarnings': [], 'lifecycle': 'l',
    }
    value.update(overrides)
    return value


class ManifestValidationTests(unittest.TestCase):
    def write(self, folder, name, value):
        path = Path(folder) / name
        path.write_text(json.dumps(value), encoding='utf-8')
        return path

    def test_a_complete_manifest_loads(self):
        with tempfile.TemporaryDirectory() as folder:
            self.assertEqual([LABEL], compat.load_manifest(self.write(folder, 'm.json', manifest()))['allowedErrors'])

    def test_malformed_manifests_are_rejected(self):
        bad = [
            {k: v for k, v in manifest().items() if k != 'lifecycle'},
            manifest(baseSpecSha256='A' * 64),
            manifest(candidateSpecSha256='short'),
            manifest(allowedErrors=[]),
            manifest(allowedErrors=[LABEL, LABEL]),
            manifest(allowedErrors=['/things added the new required request property `label`']),  # no method
            manifest(allowedErrors=['POST /things']),  # no message
            manifest(allowedErrors=['POST /things *']),  # wildcard
            manifest(allowedErrors=['POST /things added\nPOST /other x']),  # two lines in one
            manifest(allowedErrors=[LABEL + ' components']),  # would also match component changes
            manifest(allowedErrors=['POST /security added the new required request property `x`']),
        ]
        with tempfile.TemporaryDirectory() as folder:
            for i, value in enumerate(bad):
                with self.subTest(i=i), self.assertRaises(compat.ExceptionError):
                    compat.load_manifest(self.write(folder, f'{i}.json', value))


class DuplicateKeyTests(unittest.TestCase):
    def test_a_manifest_with_a_repeated_key_is_rejected(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'dup.json'
            text = json.dumps(manifest())[:-1] + ', "allowedErrors": ["GET /other removed the success response"]}'
            path.write_text(text, encoding='utf-8')
            with self.assertRaises(compat.ExceptionError):
                compat.load_manifest(path)


class SelectionTests(unittest.TestCase):
    def test_only_the_exact_base_and_candidate_select_the_exception(self):
        with tempfile.TemporaryDirectory() as folder:
            base, candidate, other = (Path(folder) / n for n in ('base.yaml', 'candidate.yaml', 'other.yaml'))
            base.write_text('base', encoding='utf-8')
            candidate.write_text('candidate', encoding='utf-8')
            other.write_text('candidate ', encoding='utf-8')
            exceptions = Path(folder) / 'exceptions'
            exceptions.mkdir()
            digest = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()  # noqa: E731
            (exceptions / 'm.json').write_text(json.dumps(manifest(
                baseSpecSha256=digest(base), candidateSpecSha256=digest(candidate))), encoding='utf-8')

            self.assertEqual(exceptions / 'm.json', compat.select(base, candidate, exceptions))
            self.assertIsNone(compat.select(base, other, exceptions))  # candidate changed again
            self.assertIsNone(compat.select(candidate, candidate, exceptions))  # after merge: base differs
            self.assertIsNone(compat.select(base, candidate, Path(folder) / 'missing'))

            (exceptions / 'n.json').write_text(json.dumps(manifest(
                id='U', baseSpecSha256=digest(base), candidateSpecSha256=digest(candidate))), encoding='utf-8')
            with self.assertRaises(compat.ExceptionError):
                compat.select(base, candidate, exceptions)  # ambiguous


class ScopeTests(unittest.TestCase):
    def test_each_line_ignores_exactly_the_change_it_names(self):
        changes = [change('added the new required request property `label`'),
                   change('added the new required request property `color`'),
                   change('removed the request property `note`', level=2)]
        self.assertEqual([LABEL], compat.ignore_lines(manifest(), changes))

    def test_a_stale_line_is_rejected(self):
        with self.assertRaises(compat.ExceptionError):
            compat.ignore_lines(manifest(), [change('added the new required request property `color`')])

    def test_a_warning_cannot_be_listed_as_an_allowed_error(self):
        line = 'POST /things removed the request property `note`'
        with self.assertRaises(compat.ExceptionError):
            compat.ignore_lines(manifest(allowedErrors=[line]), [change('removed the request property `note`', level=2)])

    def test_a_line_that_names_several_changes_is_rejected(self):
        broad = LABEL + ' added the new required request property `color`'
        changes = [change('added the new required request property `label`'),
                   change('added the new required request property `color`')]
        with self.assertRaises(compat.ExceptionError):
            compat.ignore_lines(manifest(allowedErrors=[broad]), changes)

    def test_component_and_security_changes_are_modelled_and_never_allowed(self):
        component = {'id': 'c', 'text': 'removed the schema `Thing`', 'level': 3, 'section': 'components'}
        self.assertIsNone(compat.canonical(component))
        self.assertTrue(compat.ignored_by('x components removed the schema `Thing`', component))
        self.assertFalse(compat.ignored_by(LABEL, component))
        with self.assertRaises(compat.ExceptionError):
            compat.ignore_lines(manifest(allowedErrors=[LABEL]), [component])  # LABEL names no change here

    def test_the_oasdiff_matching_rule_is_reproduced(self):
        label = change('added the new required request property `label`')
        self.assertTrue(compat.ignored_by(LABEL.upper(), label))  # case-insensitive, like oasdiff
        self.assertFalse(compat.ignored_by('POST /things/sub ' + label['text'], label))  # path must be equal
        self.assertFalse(compat.ignored_by('GET /things ' + label['text'], label))  # method must match
        self.assertFalse(compat.ignored_by(LABEL, change(label['text'], level=2)))  # only ERR


class RepositoryExceptionTests(unittest.TestCase):
    def test_the_committed_exceptions_are_valid_and_narrow(self):
        folder = ROOT / 'docs/api/compatibility-exceptions'
        manifests = sorted(folder.glob('*.json'))
        for path in manifests:
            value = compat.load_manifest(path)
            # A small, reviewed set per manifest. W01 raised the cap from 3 to 4: CR-W01-01's four findings are one logical
            # change (four fields of one list item that the control-plane grant cannot read; owner decision D-2).
            self.assertLessEqual(len(value['allowedErrors']), 4, path.name)
        # Exactly the owner-approved exceptions, each with exactly its approved findings. CR-I01-05 (PR #23) and CR-I01-08
        # (ADR-015 Amendment A5, PR #37) ended with their merges and were removed by the next contract change; CR-W01-01 is
        # ADR-015 Amendment A9.1 (W01, owner decision D-2).
        self.assertEqual(['CR-W01-01.json'], [p.name for p in manifests])
        self.assertEqual(
            [f'GET /workspaces removed the required property `items/items/{field}` from the response with the `200` status'
             for field in ('billingCountry', 'currency', 'timeZone', 'version')],
            compat.load_manifest(folder / 'CR-W01-01.json')['allowedErrors'])


if __name__ == '__main__':
    unittest.main()
