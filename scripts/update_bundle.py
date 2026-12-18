"""Build the signed, single-file client publication on the release workstation."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile


PUBLIC_KEY = "release-public.pem"


def signing_key(configuration):
    override = os.environ.get("BB_RELEASE_KEY") if configuration == "Release" else None
    if override:
        key = Path(override).expanduser().resolve(strict=True)
    else:
        data = Path(os.environ.get("XDG_DATA_HOME") or Path.home() / ".local/share")
        directory = data / "bigbrother" / (configuration.lower() + "-signing")
        if directory.resolve().is_relative_to(Path(__file__).resolve().parents[1]):
            raise ValueError("Keep the signing identity outside the source tree.")
        key = directory / "private.pem"
        if not directory.exists():
            directory.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.TemporaryDirectory(dir=directory.parent) as temp:
                stage = Path(temp) / "identity"
                stage.mkdir(mode=0o700)
                subprocess.run(["openssl", "genpkey", "-quiet", "-algorithm", "RSA",
                                "-pkeyopt", "rsa_keygen_bits:3072", "-out", stage / key.name], check=True)
                stage.rename(directory)
            print(f"Created {configuration} signing identity. Back up {key} securely.")
        if directory.is_symlink() or directory.stat().st_uid != os.getuid() or directory.stat().st_mode & 0o077:
            raise ValueError(f"Expected a private signing directory owned by the builder: {directory}")
        if not key.exists():
            raise ValueError(f"Restore the missing signing key from backup: {key}")
    if key.is_symlink() or not key.is_file() or key.stat().st_mode & 0o077:
        raise ValueError(f"Expected a private signing key readable only by its owner: {key}")
    return key


def public_key(key):
    return subprocess.check_output(["openssl", "pkey", "-in", key, "-pubout"])


def sign(key, message):
    signature = subprocess.run(
        ["openssl", "dgst", "-sha256", "-sign", key, "-sigopt", "rsa_padding_mode:pkcs1"],
        input=message, stdout=subprocess.PIPE, check=True,
    ).stdout
    if not 384 <= len(signature) <= 1024:
        raise ValueError("Use a 3072- to 8192-bit RSA release key.")
    return signature


def signed_manifest(package, key):
    metadata = json.loads(package.with_suffix(".manifest.json").read_text(encoding="utf-8-sig"))
    version = metadata["version"]
    if package.name != metadata["file"] or package.name not in (
        f"BigBrother-{version}-Client-Update.exe", f"BigBrother-{version}-Client-Setup.exe"
    ):
        raise ValueError(f"Unexpected package name: {package}")
    with package.open("rb") as source:
        digest = hashlib.file_digest(source, "sha256").hexdigest()
    size = package.stat().st_size
    if metadata["sha256"] != digest or metadata["size"] != size or not 2 <= size <= 1024**3:
        raise ValueError(f"Package differs from manifest or exceeds the transfer limit: {package}")
    message = f"BigBrother release v1\n{version}\n{package.name}\n{size}\n{digest}\n".encode()
    metadata["signature"] = base64.b64encode(sign(key, message)).decode("ascii")
    return metadata


def prepare(payload, key):
    with tempfile.NamedTemporaryFile(dir=payload, delete=False) as f:
        f.write(public_key(key))
    Path(f.name).replace(payload / PUBLIC_KEY)


def bundle(directory, version, key, payload):
    if (payload / PUBLIC_KEY).read_bytes() != public_key(key):
        raise ValueError("Installer and update signing keys differ. Rebuild the installers.")
    packages = {
        "primary": directory / f"BigBrother-{version}-Client-Update.exe",
        "legacy_bridge": directory / "BigBrother-2.2.1-Client-Update.exe",
        "legacy_setup": directory / f"BigBrother-{version}-Client-Setup.exe",
        "inventory_bridge": directory / "BigBrother-3.0.1-Client-Update.exe",
    }
    manifests = {role: signed_manifest(path, key) for role, path in packages.items()}
    primary = manifests["primary"]
    if primary.get("publication_format") != 2 or len(set(packages.values())) != 4:
        raise ValueError("Expected a routed update newer than the inventory bridge.")
    metadata = json.dumps(primary | {k: v for k, v in manifests.items() if k != "primary"},
                          ensure_ascii=False, separators=(",", ":")).encode()
    target = packages["primary"].with_suffix(".bbupdate")
    with tempfile.TemporaryDirectory(dir=directory) as temp:
        staged = Path(temp) / target.name
        with zipfile.ZipFile(staged, "x", compression=zipfile.ZIP_STORED, allowZip64=False) as archive:
            archive.writestr("release.json", metadata)
            archive.writestr("release.sig", sign(key, metadata))
            for role, path in packages.items():
                with path.open("rb") as source, archive.open(path.name, "w") as entry:
                    digest = hashlib.sha256()
                    while block := source.read(1024 * 1024):
                        digest.update(block)
                        entry.write(block)
                    if digest.hexdigest() != manifests[role]["sha256"]:
                        raise ValueError(f"Package changed while bundling: {path}")
        staged.replace(target)
    return target


def main():
    from release import verify_archive
    from version import read_version

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("configuration", choices=["Debug", "Release"])
    parser.add_argument("payload", type=Path)
    parser.add_argument("--bundle", type=Path)
    args = parser.parse_args()
    key = signing_key(args.configuration)
    if args.bundle is None:
        prepare(args.payload, key)
    else:
        if args.configuration == "Release":
            verify_archive(Path(os.environ["BB_UPDATE_BRIDGES"]), args.bundle)
        result = bundle(args.bundle, read_version(), key, args.payload)
        print(f"Single-file publication: {result}")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError, zipfile.LargeZipFile) as error:
        raise SystemExit(str(error))
