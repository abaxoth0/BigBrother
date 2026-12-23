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


def signatures(keys, message):
    encoded = ".".join(base64.b64encode(sign(key, message)).decode("ascii") for key in keys)
    if len(encoded) > 4096:
        raise ValueError("Release signatures exceed the update protocol limit.")
    return encoded


def signed_manifest(package, keys):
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
    metadata["signature"] = signatures(keys, message)
    return metadata


def prepare(payload, key):
    with tempfile.NamedTemporaryFile(dir=payload, delete=False) as f:
        f.write(public_key(key))
    Path(f.name).replace(payload / PUBLIC_KEY)


def bundle(directory, version, key, payload, previous=()):
    if (payload / PUBLIC_KEY).read_bytes() != public_key(key):
        raise ValueError("Installer and update signing keys differ. Rebuild the installers.")
    package = directory / f"BigBrother-{version}-Client-Update.exe"
    keys = [key, *previous]
    if len(keys) > 4 or len({public_key(k) for k in keys}) != len(keys):
        raise ValueError("Expected up to four distinct signing identities.")
    primary = signed_manifest(package, keys)
    if primary.get("publication_format") != 3:
        raise ValueError("Expected a standalone update.")
    metadata = json.dumps(primary, ensure_ascii=False, separators=(",", ":")).encode()
    target = package.with_suffix(".bbupdate")
    with tempfile.TemporaryDirectory(dir=directory) as temp:
        staged = Path(temp) / target.name
        with zipfile.ZipFile(staged, "x", compression=zipfile.ZIP_STORED, allowZip64=False) as archive:
            archive.writestr("release.json", metadata)
            archive.writestr("release.sig", signatures(keys, metadata))
            with package.open("rb") as source, archive.open(package.name, "w") as entry:
                digest = hashlib.sha256()
                while block := source.read(1024 * 1024):
                    digest.update(block)
                    entry.write(block)
                if digest.hexdigest() != primary["sha256"]:
                    raise ValueError(f"Package changed while bundling: {package}")
        staged.replace(target)
    return target


def main():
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
        previous = []
        if args.configuration == "Release" and os.environ.get("BB_PREVIOUS_RELEASE_KEYS"):
            for name in os.environ["BB_PREVIOUS_RELEASE_KEYS"].split(os.pathsep):
                path = Path(name).expanduser().resolve(strict=True)
                if not path.is_file() or path.stat().st_mode & 0o077:
                    raise ValueError("Expected a private previous signing identity.")
                previous.append(path)
        result = bundle(args.bundle, read_version(), key, args.payload, previous)
        print(f"Single-file publication: {result}")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError, zipfile.LargeZipFile) as error:
        raise SystemExit(str(error))
