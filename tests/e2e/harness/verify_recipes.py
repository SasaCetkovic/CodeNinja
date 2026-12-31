"""Optional offline Verify checks using installed development tools, not required by the Docker harness."""
import os
from pathlib import Path
import shutil
import unittest
from unittest import mock

from test_verify import VerifyCliTestCase


class ToolchainTests(VerifyCliTestCase):
    def check_build(self, files, command, output):
        project = Path(self.project)
        for name, contents in files.items():
            target = project / name
            target.parent.mkdir(exist_ok=True, parents=True)
            target.write_text(contents, encoding="utf-8")
        results = self.run_verify({"mode": "snapshot", "recipe": {"build": command}}, [
            {"id": key, "name": "Verify", "arguments": {"action": "build"}} for key in ("cold", "warm")
        ])
        self.assertRegex(results["cold"], r"^passed B1 .+snapshot S\w+ · current")
        self.assertRegex(results["warm"], r"^passed B2 .+snapshot S\w+ · current · reused B1")
        self.assertFalse((project / output).exists())

    @unittest.skipUnless(shutil.which("go"), "needs Go")
    def test_go(self):
        self.check_build({"go.mod": "module example.test/hello\n\ngo 1.20\n",
                          "main.go": "package main\nfunc main() {}\n"}, ["go", "build", "-o", "out/app", "."], "out")

    @unittest.skipUnless(shutil.which("cargo") and shutil.which("rustc"), "needs Rust")
    def test_cargo(self):
        # The harness changes HOME. Keep rustup's installed toolchains visible without installing anything.
        with mock.patch.dict(os.environ, RUSTUP_HOME=os.environ.get("RUSTUP_HOME", str(Path.home() / ".rustup"))):
            self.check_build({"Cargo.toml": '[package]\nname = "hello"\nversion = "0.1.0"\nedition = "2021"\n',
                              "src/main.rs": "fn main() {}\n"}, ["cargo", "build", "--offline"], "target")

    @unittest.skipUnless(os.name == "posix" and shutil.which("npm") and shutil.which("node"), "needs POSIX npm and node")
    def test_npm(self):
        self.check_build({"package.json": '{"name":"hello","scripts":{"build":"node build.cjs"}}',
                          "build.cjs": "const fs = require('node:fs'); fs.mkdirSync('dist'); fs.writeFileSync('dist/hello', 'ok');"},
                         ["npm", "--offline", "run", "build"], "dist")


if __name__ == "__main__":
    unittest.main()
