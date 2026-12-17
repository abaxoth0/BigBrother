"""Check the direct-browser matrix against independently logged fixture requests."""

import argparse
import ipaddress
import json
from collections import Counter
from pathlib import Path


def rows(path):
    return [
        json.loads(line)
        for line in path.read_text(encoding="utf-8-sig").splitlines()
        if line.strip()
    ]


def qualify(browser_log, events, require_ech_offer=False, origin_address=None):
    checks = rows(browser_log)
    if not checks or checks[0].get("event") != "start":
        raise ValueError("Missing browser start")
    start = checks[0]
    tag, phase, mode = start["tag"], start["phase"], start["mode"]
    if phase not in {"baseline", "filtered"} or mode not in {
        "http",
        "https",
        "h3",
        "clear-sni",
        "reuse",
        "ech-policy",
    }:
        raise ValueError("Unknown qualification case")
    error = next(
        (row["message"].splitlines()[0] for row in checks if row["event"] == "error"),
        "",
    )
    if error or checks[-1].get("event") != "pass":
        raise ValueError(error or "Browser run incomplete")
    if "standardUser=True exit=0" not in browser_log.with_suffix(".status").read_text(
        encoding="utf-8-sig"
    ):
        raise ValueError("Missing standard-user success")
    expected = {"first": "allow", "image": "allow"}
    if phase == "baseline" and mode != "ech-policy":
        expected["second"] = "deny"
    requests = [
        r
        for r in events
        if r.get("kind") == "origin" and r.get("token", "").startswith(tag + "-")
    ]
    counts = Counter(r["token"].removeprefix(tag + "-") for r in requests)
    if counts != Counter(expected.keys()):
        raise ValueError(f"Incorrect server receipts {dict(counts)}")
    for r in requests:
        if origin_address is not None and (
            not r.get("address") or ipaddress.ip_address(r["address"]) != origin_address
        ):
            raise ValueError(f"Expected origin address {origin_address}, got {r.get('address')}")
        token = r["token"].removeprefix(tag + "-")
        if r["host"] != expected[token] + ".bbqual.test":
            raise ValueError("Receipt for unexpected hostname")
        if bool(r["sni"]) != (mode != "http"):
            raise ValueError(
                f"Unexpected transport for {mode}: {r['protocol']} SNI={r['sni']}"
            )
        if phase == "filtered" and mode != "http" and r["sni"] != "allow.bbqual.test":
            raise ValueError(f"Unapproved TLS handshake name {r['sni']}")
        if mode == "h3" and r["protocol"] != "HTTP/3.0":
            raise ValueError(f"Requested HTTP/3 negotiated {r['protocol']}")
    if mode == "ech-policy" and any(r.get("ech_accepted") is not (phase == "baseline") for r in requests):
        raise ValueError("ECH acceptance must be confirmed before policy and absent afterwards")
    if mode == "reuse":
        attempts = [
            row.get("size")
            for row in checks
            if row.get("event") == "image" and row.get("token") == "second"
            and row.get("host") == "deny.bbqual.test"
        ]
        if len(attempts) != 1 or attempts[0] not in ({"1x1"} if phase == "baseline" else {"error", "timeout"}):
            raise ValueError("Missing or unexpected cross-origin image result")
        if {r["protocol"] for r in requests} != {"HTTP/2.0"} or len({r["connection"] for r in requests}) != 1:
            raise ValueError("Reuse case requires one HTTP/2 connection")
        if any(r["sni"] != "allow.bbqual.test" for r in requests):
            raise ValueError("Reuse case requires the allowed handshake first")
        if phase == "baseline" and not any(
            r["host"] == "deny.bbqual.test" and r["path"] == "/pixel.png" for r in requests
        ):
            raise ValueError("Missing cross-origin image on the shared connection")
    hello_by_connection = {
        row["connection"]: row["ech_extension"]
        for row in events
        if row.get("kind") == "hello"
        and row.get("connection")
        and requests
        and row.get("time", "") <= max(r.get("time", "") for r in requests)
    }
    offered = {
        hello_by_connection.get(r["connection"]) for r in requests if r.get("sni")
    }
    if require_ech_offer and mode == "https" and start["browser"] != "curl" and offered != {True}:
        raise ValueError("Ordinary browser HTTPS requires a recorded ECH offer in this regression")
    if mode == "clear-sni" and offered != {False}:
        raise ValueError(
            "Clear-SNI control needs a recorded handshake without the ECH extension"
        )
    return {
        "browser": start["browser"],
        "version": start["version"],
        "phase": phase,
        "ech_extension": list(offered) if len(offered) <= 1 else "mixed",
        "mode": mode,
        "received": dict(counts),
        "protocols": sorted({r["protocol"] for r in requests}),
        "tls": sorted({r["tls"] for r in requests if r.get("tls")}),
        "authority_differs_from_sni": any(
            r.get("sni") and r["sni"] != r["host"] for r in requests
        ),
    }


def verify(result, events, require_ech_offer=False, origin_address=None):
    directory = result.parent if result.is_file() else result
    session = (directory / "session.txt").read_text(encoding="utf-8-sig")
    tags = [
        line.split(" START ", 1)[1].split()[0]
        for line in session.splitlines()
        if " START " in line
    ]
    if not tags:
        raise ValueError("No browser runs recorded")
    if result.is_file():
        if result.suffix != ".jsonl" or result.stem not in tags:
            raise ValueError(f"{result} does not match a scheduled case")
        tags = [result.stem]
    errors = [
        line
        for line in session.splitlines()
        if any(marker in line for marker in (" MISSING ", " TIMEOUT ", " ERROR "))
    ]
    if "CLEAN user=False directory=False" not in session or "profile=True" in session:
        errors.append("Guest cleanup is incomplete")
    results = []
    for tag in tags:
        try:
            results.append(qualify(directory / (tag + ".jsonl"), events, require_ech_offer, origin_address))
        except (ValueError, KeyError, OSError) as exc:
            errors.append(f"{tag}: {exc}")
    return results, errors


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("result", type=Path)
    parser.add_argument("origin_log", type=Path)
    parser.add_argument(
        "--baseline",
        type=Path,
        action="append",
        help="Require a passing baseline for each matching browser, version and mode",
    )
    parser.add_argument(
        "--require-ech-offer",
        action="store_true",
        help="Require an ECH extension on ordinary browser HTTPS connections, including controls",
    )
    parser.add_argument(
        "--origin-address", type=ipaddress.ip_address,
        help="Require every receipt in both phases to use the specified fixture IP",
    )
    args = parser.parse_args()
    events = rows(args.origin_log)
    results, errors = verify(args.result, events, args.require_ech_offer, args.origin_address)
    if not args.baseline and any(r["phase"] == "filtered" for r in results):
        errors.append("Filtered results require a matching --baseline")
    if args.baseline:
        controls = set()
        for directory in args.baseline:
            before, failures = verify(directory, events, args.require_ech_offer, args.origin_address)
            errors.extend(failures)
            controls.update(
                (r["browser"], r["version"], r["mode"])
                for r in before
                if r["phase"] == "baseline"
            )
        errors.extend(
            f"Missing positive control for {r['browser']} {r['mode']}"
            for r in results
            if (r["browser"], r["version"], r["mode"]) not in controls
        )
    for result in results:
        print(json.dumps(result))
    for error in errors:
        print(error)
    raise SystemExit(int(bool(errors)))
