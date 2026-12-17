"""Build the private fixture and stage only public test assets for Windows 10."""

import argparse
import hashlib
import ipaddress
import os
import shutil
import sqlite3
import ssl
import subprocess
import zipfile
from pathlib import Path

BASE = Path(__file__).resolve().parent


def build(args):
    stage, private = args.stage.resolve(), args.private.resolve()
    if private.is_relative_to(stage) or stage.is_relative_to(private):
        raise ValueError("Keep the private origin directory outside the shared stage")
    for directory in (stage, private):
        directory.mkdir(mode=0o700, exist_ok=True, parents=True)
        if any(directory.iterdir()):
            raise ValueError(f"Use an empty directory for {directory}")
    env = dict(os.environ, BB_MATRIX_HOST=str(args.host))
    subprocess.run(
        ["sh", BASE / "origin/make-certs.sh"], cwd=private, env=env, check=True
    )
    subprocess.run(
        ["go", "build", "-o", private / "origin", "."],
        cwd=BASE / "origin",
        env=dict(env, CGO_ENABLED="0"),
        check=True,
    )
    database = private / "nss"
    database.mkdir()
    subprocess.run(
        ["certutil", "-N", "-d", "sql:" + str(database), "--empty-password"], check=True
    )
    subprocess.run(
        [
            "certutil",
            "-A",
            "-d",
            "sql:" + str(database),
            "-n",
            "Fixture CA",
            "-t",
            "C,,",
            "-i",
            private / "ca.pem",
        ],
        check=True,
    )
    shutil.copyfile(database / "cert9.db", stage / "cert9.db")
    shutil.copyfile(private / "ca.pem", stage / "ca.pem")
    shutil.copyfile(private / "spki.txt", stage / "spki.txt")

    # Chromium's per-profile ServerCertificate schema v1. Trust just this encoded leaf in Yandex.
    leaf = ssl.PEM_cert_to_DER_cert((private / "leaf.pem").read_text())
    with sqlite3.connect(stage / "ServerCertificate") as db:
        db.execute(
            "CREATE TABLE meta(key LONGVARCHAR NOT NULL UNIQUE PRIMARY KEY, value LONGVARCHAR)"
        )
        db.executemany(
            "INSERT INTO meta VALUES (?,?)",
            [("version", "1"), ("last_compatible_version", "1")],
        )
        db.execute(
            "CREATE TABLE certificates(sha256hash_hex TEXT PRIMARY KEY, der_cert BLOB NOT NULL, "
            "trust_settings BLOB NOT NULL)"
        )
        # CertificateMetadata.trust.trust_type = CERTIFICATE_TRUST_TYPE_TRUSTED.
        db.execute(
            "INSERT INTO certificates VALUES (?,?,?)",
            (hashlib.sha256(leaf).hexdigest(), leaf, bytes.fromhex("0a020803")),
        )
    shutil.copyfile(args.geckodriver, stage / "geckodriver.exe")
    for name in ("run-guest.ps1", "run-child.ps1", "fixture-hosts.ps1", "test-dns.ps1", "browser.cjs"):
        shutil.copyfile(BASE / name, stage / name)
    with zipfile.ZipFile(
        stage / "runtime.zip", "w", zipfile.ZIP_DEFLATED, compresslevel=2
    ) as z:
        z.write(args.node, "node.exe")
        for path in sorted(args.playwright.rglob("*")):
            if path.is_file():
                z.write(
                    path,
                    Path("node_modules/playwright-core")
                    / path.relative_to(args.playwright),
                )
    print(
        f"Start {private / 'origin'} in {private} with BB_MATRIX_HOST={args.host} BB_MATRIX_GUEST={args.guest}."
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("stage", "private", "node", "playwright", "geckodriver"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--host", type=ipaddress.ip_address, required=True)
    parser.add_argument("--guest", type=ipaddress.ip_address, required=True)
    build(parser.parse_args())
