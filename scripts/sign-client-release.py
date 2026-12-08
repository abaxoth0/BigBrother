#!/usr/bin/env python3
"""Sign a qualified client package on an independently controlled release workstation."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile


def sign(package, key):
    metadata = json.loads(package.with_suffix(".manifest.json").read_text(encoding="utf-8-sig"))
    version = metadata["version"]
    if package.name != metadata["file"] or package.name not in (
        f"BigBrother-{version}-Client-Update.exe", f"BigBrother-{version}-Client-Setup.exe"
    ):
        raise ValueError(f"Unexpected package name: {package}")
    with package.open("rb") as source:
        digest = hashlib.file_digest(source, "sha256").hexdigest()
    size = package.stat().st_size
    if metadata["sha256"] != digest or metadata["size"] != size:
        raise ValueError(f"Package differs from manifest: {package}")
    message = f"BigBrother release v1\n{version}\n{package.name}\n{size}\n{digest}\n".encode()
    signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(key),
                                "-sigopt", "rsa_padding_mode:pkcs1"],
                               input=message, stdout=subprocess.PIPE, check=True).stdout
    if not 384 <= len(signature) <= 1024:
        raise ValueError("Use a 3072- to 8192-bit RSA release key.")
    target = package.with_suffix(".exe.sig")
    with tempfile.NamedTemporaryFile(dir=package.parent, delete=False) as output:
        output.write(base64.b64encode(signature) + b"\n")
    Path(output.name).replace(target)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--key", required=True, type=Path)
    parser.add_argument("packages", nargs="+", type=Path)
    args = parser.parse_args()
    for package in args.packages:
        sign(package, args.key)
