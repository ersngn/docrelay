import hashlib
import json
import sys
import tempfile
import unittest
from unittest import mock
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
            # A small, reviewed set per manifest: at most three, unless the validator's pinned exemption names this exact
            # manifest (only CR-W01-01, with exactly its four approved findings).
            if value['id'] in compat.LIMIT_EXEMPTIONS:
                self.assertEqual(compat.LIMIT_EXEMPTIONS[value['id']][2], tuple(value['allowedErrors']), path.name)
            else:
                self.assertLessEqual(len(value['allowedErrors']), compat.MAX_ALLOWED_ERRORS, path.name)
        self.assertEqual(3, compat.MAX_ALLOWED_ERRORS)
        self.assertEqual([], sorted(compat.LIMIT_EXEMPTIONS))
        # Exactly the owner-approved exceptions, each with exactly its approved findings. CR-I01-05 (PR #23), CR-I01-08
        # (ADR-015 Amendment A5, PR #37) and CR-W01-01 (ADR-015 Amendment A9.1, PR #41) ended with their merges and were
        # removed by the next contract change; so was CR-T03-01 (ADR-022 decision 4, PR #75), removed by W02-T01. CR-W02-01 is
        # ADR-023 (W02-T01, owner approval 2026-12-19): the retentionDays nullability, one finding per operation returning
        # the shared SettingsView.
        self.assertEqual(['CR-W02-01.json'], [p.name for p in manifests])
        value = compat.load_manifest(folder / 'CR-W02-01.json')
        self.assertEqual(
            [f'{op} the response property `retentionDays` became nullable for the status `200`' for op in (
                'GET /workspaces/{workspaceId}/settings', 'PATCH /workspaces/{workspaceId}/settings',
                'PUT /workspaces/{workspaceId}/retention')],
            value['allowedErrors'])
        self.assertEqual('320458ac4de7fd9419cbf0f7fed5d7e6a271eac1', value['baseRef'])

    def test_cr_w02_01_touches_only_retention_days_of_the_settings_view(self):
        value = compat.load_manifest(ROOT / 'docs/api/compatibility-exceptions/CR-W02-01.json')
        operations = {'GET /workspaces/{workspaceId}/settings', 'PATCH /workspaces/{workspaceId}/settings', 'PUT /workspaces/{workspaceId}/retention'}
        for line in value['allowedErrors']:
            method, path, message = line.split(' ', 2)
            self.assertIn(f'{method} {path}', operations, line)
            self.assertEqual('the response property `retentionDays` became nullable for the status `200`', message, line)
        # Beside the approved changes, any other ERR change is never ignored (an extra breaking change still fails).
        changes = [change(line.split(' ', 2)[2], operation=line.split(' ', 2)[0], path=line.split(' ', 2)[1]) for line in value['allowedErrors']]
        extra = change('the response property `defaultAccessPolicy` became nullable for the status `200`', operation='GET',
                       path='/workspaces/{workspaceId}/settings')
        self.assertEqual(value['allowedErrors'], compat.ignore_lines(value, changes + [extra]))
        self.assertFalse(any(compat.ignored_by(line, extra) for line in value['allowedErrors']))



class NarrownessLimitTests(unittest.TestCase):
    """
    The general limit stays three; more findings are allowed only for an exact, pinned exemption. The exemption mechanism is
    exercised with the retired CR-W01-01 values as fixture data (its manifest was removed by T03-T01, its lifecycle rule).
    """

    APPROVED = {
        'id': 'CR-W01-01', 'story': 'W01', 'pullRequest': 41, 'approvedBy': 'owner (fixture)', 'approvedOn': '2026-12-09',
        'reason': 'fixture', 'baseRef': 'a6a117fa470e6e7346f9471a32eb9fe87219fc83',
        'baseSpecSha256': 'd398f07095200f1791f6ee76527613973c8f8c22af1cd18bafed7ac7c1eb4ca8',
        'candidateSpecSha256': 'e25c4460be0e9ce7d59e19f8b577b814387b153e3f95c71fcf0d9efeb1f791b8',
        'allowedErrors': [f'GET /workspaces removed the required property `items/items/{field}` from the response with the `200` status'
                          for field in ('billingCountry', 'currency', 'timeZone', 'version')],
        'knownWarnings': [], 'lifecycle': 'fixture',
    }

    def setUp(self):
        patcher = mock.patch.dict(compat.LIMIT_EXEMPTIONS, {'CR-W01-01': (
            self.APPROVED['baseSpecSha256'], self.APPROVED['candidateSpecSha256'], tuple(self.APPROVED['allowedErrors']))})
        patcher.start()
        self.addCleanup(patcher.stop)

    def load(self, value):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'm.json'
            path.write_text(json.dumps(value), encoding='utf-8')
            return compat.load_manifest(path)

    def approved(self):
        return json.loads(json.dumps(self.APPROVED))

    def test_three_findings_load_and_four_are_refused_for_any_other_manifest(self):
        lines = [f'POST /things added the new required request property `p{i}`' for i in range(4)]
        self.assertEqual(lines[:3], self.load(manifest(allowedErrors=lines[:3]))['allowedErrors'])
        with self.assertRaisesRegex(compat.ExceptionError, 'at most 3 allowedErrors'):
            self.load(manifest(allowedErrors=lines))

    def test_the_pinned_exemption_loads_with_exactly_its_four_findings(self):
        value = self.load(self.approved())
        self.assertEqual(4, len(value['allowedErrors']))
        self.assertEqual(compat.LIMIT_EXEMPTIONS['CR-W01-01'],
                         (value['baseSpecSha256'], value['candidateSpecSha256'], tuple(value['allowedErrors'])))

    def test_an_unrelated_exception_cannot_use_the_four_finding_allowance(self):
        for other_id in ('CR-W01-02', 'CR-X', 'cr-w01-01'):
            with self.subTest(other_id), self.assertRaisesRegex(compat.ExceptionError, 'at most 3'):
                self.load({**self.approved(), 'id': other_id})

    def test_an_additional_or_changed_finding_fails(self):
        approved = self.approved()
        extra = 'GET /workspaces removed the required property `items/items/name` from the response with the `200` status'
        variants = {
            'one more': approved['allowedErrors'] + [extra],
            'one replaced': approved['allowedErrors'][:3] + [extra],
            'reordered': list(reversed(approved['allowedErrors'])),
        }
        for label, lines in variants.items():
            with self.subTest(label), self.assertRaisesRegex(compat.ExceptionError, 'at most 3'):
                self.load({**approved, 'allowedErrors': lines})

    def test_a_changed_base_or_candidate_fingerprint_invalidates_the_exception(self):
        approved = self.approved()
        for key in ('baseSpecSha256', 'candidateSpecSha256'):
            with self.subTest(key), self.assertRaisesRegex(compat.ExceptionError, 'at most 3'):
                self.load({**approved, key: 'f' * 64})
        # And select() never applies it to another comparison: a changed candidate spec, or any other base spec.
        with tempfile.TemporaryDirectory() as folder:
            changed = Path(folder) / 'candidate.yaml'
            changed.write_bytes((ROOT / 'docs/api/openapi.yaml').read_bytes() + b'# changed\n')
            other_base = Path(folder) / 'base.yaml'
            other_base.write_text('openapi: 3.1.1\n', encoding='utf-8')
            exceptions = str(ROOT / 'docs/api/compatibility-exceptions')
            self.assertIsNone(compat.select(str(other_base), str(ROOT / 'docs/api/openapi.yaml'), exceptions))
            self.assertIsNone(compat.select(str(other_base), str(changed), exceptions))

    def test_an_unlisted_err_change_beside_the_approved_ones_is_never_ignored(self):
        approved = self.load(self.approved())
        changes = [change(line.split(' ', 2)[2], operation='GET', path='/workspaces') for line in approved['allowedErrors']]
        extra = change('removed the required property `items/items/name` from the response with the `200` status',
                       operation='GET', path='/workspaces')
        self.assertEqual(approved['allowedErrors'], compat.ignore_lines(approved, changes + [extra]))
        self.assertFalse(any(compat.ignored_by(line, extra) for line in approved['allowedErrors']))

    def test_create_and_get_workspace_are_untouched_by_the_exception(self):
        for line in self.load(self.approved())['allowedErrors']:
            self.assertTrue(line.startswith('GET /workspaces removed the required property `items/items/'), line)
            self.assertFalse(line.startswith('POST '), line)
            self.assertNotIn('{workspaceId}', line)

if __name__ == '__main__':
    unittest.main()
