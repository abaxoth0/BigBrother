#!/usr/bin/env python3
"""Sign a qualified client package on an independently controlled release workstation."""
import argparse
from pathlib import Path
import tempfile

from update_bundle import signed_manifest


def sign(package, key):
    signature = signed_manifest(package, [key])["signature"]
    target = package.with_suffix(".exe.sig")
    with tempfile.NamedTemporaryFile(dir=package.parent, delete=False) as output:
        output.write(signature.encode("ascii") + b"\n")
    Path(output.name).replace(target)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--key", required=True, type=Path)
    parser.add_argument("packages", nargs="+", type=Path)
    args = parser.parse_args()
    for package in args.packages:
        sign(package, args.key)
