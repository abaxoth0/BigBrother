"""Place the two fixed-layout upgrade packages beside a new client release."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


def verified_pair(directory, version):
    exe = directory / f"BigBrother-{version}-Client-Update.exe"
    manifest = exe.with_suffix(".manifest.json")
    if not exe.exists() and not manifest.exists():
        return None
    data = json.loads(manifest.read_text(encoding="utf-8"))
    digest = hashlib.sha256()
    with exe.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    if (data["file"] != exe.name or data["version"] != version or data["sha256"] != digest.hexdigest()
            or data["size"] != exe.stat().st_size or exe.stat().st_size == 0):
        raise ValueError(f"Invalid compatibility package: {exe}")
    return exe, manifest


def stage(output, previous):
    for version in ("3.0.1", "2.2.1"):
        if verified_pair(output, version):
            continue
        with tempfile.TemporaryDirectory(dir=output) as directory:
            temporary = Path(directory)
            pair = verified_pair(previous, version)
            if pair:
                for path in pair:
                    shutil.copy2(path, temporary / path.name)
            elif version == "2.2.1":
                subprocess.run([Path(__file__).with_name("build-legacy-update-bridge.sh"), temporary], check=True)
            else:
                raise ValueError("Set BB_UPDATE_BRIDGES to the folder containing the 3.0.1 "
                                 "Client-Update executable and manifest from the 3.0.1 build.")
            staged = verified_pair(temporary, version)
            if not staged:
                raise ValueError(f"Missing compatibility package for {version}")
            for path in staged:
                path.replace(output / path.name)


if __name__ == "__main__":
    root = Path(__file__).resolve().parents[1]
    try:
        stage(Path(sys.argv[1]), Path(os.environ.get("BB_UPDATE_BRIDGES", root / "dist/installers")))
    except (OSError, ValueError, KeyError) as error:
        sys.exit(str(error))
