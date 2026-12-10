"""Regression tests for scripts/cloud-setup.sh SDK provisioning (ADR-012 servicing, CVE-2026-128145 follow-up n2).

Each test runs the real script in a sandbox whose PATH holds only fakes (dotnet, curl, git, node, npm) and the few real
utilities the script needs. Nothing is downloaded: the fake curl hands out a fake dotnet-install.sh.
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPT = REPO / "scripts" / "cloud-setup.sh"
BASH = shutil.which("bash")
REAL_TOOLS = ("bash", "mktemp", "rm", "dirname", "cat", "cp", "mkdir", "chmod")

FAKE_DOTNET = """#!/bin/sh
case "$1" in
  --list-sdks) cat "$(dirname "$0")/sdks.txt" ;;
  --list-runtimes) echo "Microsoft.NETCore.App 10.0.16 [$(dirname "$0")/shared/Microsoft.NETCore.App]" ;;
  *) exit 2 ;;
esac
"""

FAKE_CURL = """#!/bin/sh
echo "curl $*" >> "$SANDBOX_LOG"
[ "${FAKE_CURL_FAIL:-0}" = 1 ] && exit 22
out=""
while [ $# -gt 0 ]; do [ "$1" = "-o" ] && out="$2"; shift; done
cat "$FAKE_INSTALLER" > "$out"
"""

# Fake dotnet-install.sh: records its arguments, then creates a dotnet that lists exactly the requested version.
FAKE_INSTALLER = """#!/bin/sh
echo "install $*" >> "$SANDBOX_LOG"
[ "${FAKE_INSTALL_FAIL:-0}" = 1 ] && exit 1
version=""; dir=""
while [ $# -gt 0 ]; do
  case "$1" in --version) version="$2" ;; --install-dir) dir="$2" ;; esac
  shift
done
[ "${FAKE_INSTALL_NOTHING:-0}" = 1 ] && exit 0
mkdir -p "$dir"
cp "$FAKE_DOTNET_TEMPLATE" "$dir/dotnet"; chmod +x "$dir/dotnet"
echo "$version [$dir/sdk]" > "$dir/sdks.txt"
"""


class CloudSetupSdkTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp(prefix="cloud-setup-"))
        self.addCleanup(shutil.rmtree, self.root, ignore_errors=True)
        self.bin = self.root / "bin"
        self.home = self.root / "home"
        self.bin.mkdir()
        self.home.mkdir()
        self.log = self.root / "log.txt"
        self.log.touch()
        for tool in REAL_TOOLS:
            os.symlink(shutil.which(tool), self.bin / tool)
        os.symlink(sys.executable, self.bin / "python3")
        self.write(self.bin / "git", '#!/bin/sh\n[ -n "$FAKE_GIT_TOPLEVEL" ] && echo "$FAKE_GIT_TOPLEVEL" && exit 0\nexit 1\n')
        self.search = self.root / "search"
        self.search.mkdir()
        self.write(self.bin / "node", "#!/bin/sh\necho v26.13.1\n")
        self.write(self.bin / "npm", "#!/bin/sh\necho 11.0.0\n")
        self.write(self.bin / "curl", FAKE_CURL)
        self.template = self.write(self.root / "dotnet-template", FAKE_DOTNET)
        self.installer = self.write(self.root / "installer.sh", FAKE_INSTALLER)
        self.global_json = self.root / "global.json"
        self.set_global("10.0.405", "latestPatch")

    @staticmethod
    def write(path, text):
        path.write_text(textwrap.dedent(text), encoding="utf-8")
        path.chmod(0o755)
        return path

    def set_global(self, version, roll):
        sdk = {"version": version, "allowPrerelease": False}
        if roll is not None:
            sdk["rollForward"] = roll
        self.global_json.write_text(json.dumps({"sdk": sdk}), encoding="utf-8")

    def path_dotnet(self, *sdks):
        """Puts a dotnet on PATH whose --list-sdks prints the given versions."""
        self.write(self.bin / "dotnet", FAKE_DOTNET)
        (self.bin / "sdks.txt").write_text("".join(f"{v} [/usr/share/dotnet/sdk]\n" for v in sdks), encoding="utf-8")

    def clone(self, path):
        """Creates a DocRelay-like checkout (global.json next to DocRelay.slnx) and returns its global.json."""
        path.mkdir(parents=True)
        (path / "DocRelay.slnx").write_text("<Solution />", encoding="utf-8")
        target = path / "global.json"
        shutil.copy(self.global_json, target)
        return target

    def run_setup(self, global_json=None, explicit=True, cwd=None, **env):
        """Runs the script. The discovery search is confined to the sandbox, so it never finds a real checkout."""
        environment = {
            "PATH": str(self.bin), "HOME": str(self.home), "SANDBOX_LOG": str(self.log),
            "FAKE_INSTALLER": str(self.installer), "FAKE_DOTNET_TEMPLATE": str(self.template),
            "DOCRELAY_SEARCH_ROOTS": str(self.search),
        }
        if explicit:
            environment["DOCRELAY_GLOBAL_JSON"] = str(global_json or self.global_json)
        environment.update(env)
        return subprocess.run([BASH, str(SCRIPT)], env=environment, cwd=cwd or self.root, capture_output=True,
                              text=True, timeout=60)

    def calls(self):
        return self.log.read_text(encoding="utf-8").splitlines()

    def test_compatible_installed_sdk_is_used_without_download(self):
        self.path_dotnet("8.0.420", "10.0.405", "10.0.407")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Using .NET SDK 10.0.407 from", result.stdout)
        self.assertIn(f'DOTNET_ROOT="{self.bin.resolve()}"', result.stdout)
        self.assertEqual(self.calls(), [])

    def test_exact_version_is_accepted(self):
        self.path_dotnet("10.0.405")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Using .NET SDK 10.0.405", result.stdout)
        self.assertEqual(self.calls(), [])

    def test_only_incompatible_sdks_installs_the_global_json_version(self):
        # Older patch in the band, another feature band and another major: none satisfies 10.0.405 + latestPatch.
        self.path_dotnet("10.0.404", "10.0.116", "10.0.500", "9.0.410", "11.0.100")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("No compatible .NET SDK installed; provisioning 10.0.405", result.stdout)
        self.assertEqual(self.calls()[1], f"install --version 10.0.405 --install-dir {self.home}/.dotnet")
        self.assertIn(f"Using .NET SDK 10.0.405 from {self.home.resolve()}/.dotnet", result.stdout)

    def test_no_sdk_installed_installs_the_global_json_version(self):
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(self.calls()[0].startswith("curl --fail --location"))
        self.assertIn("https://dot.net/v1/dotnet-install.sh", self.calls()[0])
        self.assertEqual(self.calls()[1], f"install --version 10.0.405 --install-dir {self.home}/.dotnet")
        self.assertIn("Microsoft.NETCore.App 10.0.16", result.stdout)

    def test_version_comes_from_global_json_not_the_script(self):
        self.set_global("10.0.412", "latestPatch")
        self.path_dotnet("10.0.405")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls()[1], f"install --version 10.0.412 --install-dir {self.home}/.dotnet")

    def test_previously_provisioned_home_sdk_is_reused(self):
        dotnet_dir = self.home / ".dotnet"
        dotnet_dir.mkdir()
        self.write(dotnet_dir / "dotnet", FAKE_DOTNET)
        (dotnet_dir / "sdks.txt").write_text("10.0.405 [x]\n", encoding="utf-8")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls(), [])

    def test_disable_roll_forward_requires_the_exact_version(self):
        self.set_global("10.0.405", "disable")
        self.path_dotnet("10.0.407")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls()[1], f"install --version 10.0.405 --install-dir {self.home}/.dotnet")

    def test_failed_installation_fails_clearly(self):
        self.path_dotnet("10.0.404")
        result = self.run_setup(FAKE_INSTALL_FAIL="1")
        self.assertEqual(result.returncode, 1)
        self.assertIn("Installing .NET SDK 10.0.405 failed; the global.json requirement cannot be satisfied",
                      result.stderr)
        self.assertNotIn("Using .NET SDK", result.stdout)

    def test_failed_download_fails_clearly(self):
        result = self.run_setup(FAKE_CURL_FAIL="1")
        self.assertEqual(result.returncode, 1)
        self.assertIn("Installing .NET SDK 10.0.405 failed", result.stderr)
        self.assertEqual(len(self.calls()), 1)

    def test_installation_without_a_usable_sdk_fails_clearly(self):
        result = self.run_setup(FAKE_INSTALL_NOTHING="1")
        self.assertEqual(result.returncode, 1)
        self.assertIn(".NET SDK 10.0.405 is still not available after installation", result.stderr)

    def test_unsupported_roll_forward_fails_before_any_download(self):
        self.set_global("10.0.405", "latestMajor")
        result = self.run_setup()
        self.assertEqual(result.returncode, 1)
        self.assertIn("rollForward 'latestMajor' is not supported", result.stderr)
        self.assertEqual(self.calls(), [])

    def test_patch_roll_forward_accepts_a_higher_patch_in_the_band(self):
        self.set_global("10.0.405", "patch")
        self.path_dotnet("10.0.406", "10.0.500")
        result = self.run_setup()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Using .NET SDK 10.0.406", result.stdout)
        self.assertEqual(self.calls(), [])

    def test_missing_explicit_global_json_fails_clearly(self):
        result = self.run_setup(global_json=self.root / "absent.json")
        self.assertEqual(result.returncode, 1)
        self.assertIn("Cannot find global.json at DOCRELAY_GLOBAL_JSON", result.stderr)
        self.assertEqual(self.calls(), [])

    # global.json discovery without DOCRELAY_GLOBAL_JSON (cloud environment variables are not set during setup).
    def assert_discovered(self, result, global_json):
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(f"{global_json} requires .NET SDK 10.0.405", result.stdout)

    def test_discovers_the_git_top_level(self):
        target = self.clone(self.root / "repo")
        self.path_dotnet("10.0.405")
        self.assert_discovered(self.run_setup(explicit=False, FAKE_GIT_TOPLEVEL=str(target.parent)), target)

    def test_discovers_claude_project_dir(self):
        target = self.clone(self.root / "project")
        self.path_dotnet("10.0.405")
        self.assert_discovered(self.run_setup(explicit=False, CLAUDE_PROJECT_DIR=str(target.parent)), target)

    def test_discovers_the_working_directory(self):
        target = self.clone(self.root / "cwd")
        self.path_dotnet("10.0.405")
        self.assert_discovered(self.run_setup(explicit=False, cwd=target.parent), target)

    def test_discovers_the_single_clone_by_bounded_search(self):
        target = self.clone(self.search / "user" / "docrelay")
        (self.search / "user" / "other").mkdir()
        (self.search / "user" / "other" / "global.json").write_text("{}", encoding="utf-8")  # no DocRelay.slnx
        self.path_dotnet("10.0.405")
        self.assert_discovered(self.run_setup(explicit=False), target.resolve())

    def test_several_clones_fail_clearly(self):
        self.clone(self.search / "a" / "docrelay")
        self.clone(self.search / "b" / "docrelay")
        result = self.run_setup(explicit=False)
        self.assertEqual(result.returncode, 1)
        self.assertIn("Several DocRelay clones found", result.stderr)
        self.assertEqual(self.calls(), [])

    def test_no_clone_fails_clearly(self):
        (self.search / "elsewhere").mkdir()
        (self.search / "elsewhere" / "global.json").write_text("{}", encoding="utf-8")  # not a DocRelay checkout
        result = self.run_setup(explicit=False)
        self.assertEqual(result.returncode, 1)
        self.assertIn("Cannot find the DocRelay clone", result.stderr)
        self.assertEqual(self.calls(), [])

    def test_repository_global_json_is_readable(self):
        version = json.loads((REPO / "global.json").read_text(encoding="utf-8"))["sdk"]["version"]
        self.path_dotnet(version)
        result = self.run_setup(global_json=REPO / "global.json")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(f"Using .NET SDK {version}", result.stdout)


if __name__ == "__main__":
    unittest.main()
