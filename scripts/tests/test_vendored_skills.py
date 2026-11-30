"""Guards the vendored Impeccable skill (owner decision, F05 tooling preflight): manual invocation
only, no native engine, no launcher instructions, no hooks, upstream attribution kept."""
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SKILL = ROOT / ".claude" / "skills" / "impeccable"


class VendoredImpeccableSkillTests(unittest.TestCase):
    def test_no_engine_launcher_or_hooks_are_vendored(self):
        self.assertFalse((SKILL / "scripts").exists(), "scripts/ (native engine launcher) must not be vendored")
        for pattern in ("hooks.json", "*.sh", "*.cmd", "*.js", "*.mjs", "*.exe"):
            self.assertEqual(list(SKILL.rglob(pattern)), [], pattern)

    def test_skill_is_manual_only_and_never_instructs_running_the_launcher(self):
        text = (SKILL / "SKILL.md").read_text(encoding="utf-8")
        front = text.split("---", 2)[1]
        self.assertIn("disable-model-invocation: true", front)
        self.assertIsNone(re.search(r'"\$\{CLAUDE_SKILL_DIR\}/scripts/impeccable', text), "SKILL.md must not invoke the launcher")
        self.assertNotIn("npx impeccable install", text.replace("never use `npx impeccable`", ""))
        self.assertIn("DocRelay equivalents", text)
        self.assertIn("No launcher in this repository", text)

    def test_upstream_attribution_and_license_are_kept(self):
        self.assertIn("Apache License", (SKILL / "LICENSE").read_text(encoding="utf-8"))
        self.assertTrue((SKILL / "NOTICE.md").is_file())
        self.assertIn("skill-v4.12.0", (SKILL / "SKILL.md").read_text(encoding="utf-8"))

    def test_project_settings_register_no_hooks(self):
        settings = (ROOT / ".claude" / "settings.json").read_text(encoding="utf-8")
        self.assertNotIn('"hooks"', settings)


if __name__ == "__main__":
    unittest.main()
