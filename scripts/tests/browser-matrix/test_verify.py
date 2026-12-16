import ipaddress
import json
import tempfile
import unittest
from pathlib import Path

from verify import qualify, verify


class QualificationTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.log = self.root / "run.jsonl"
        self.log.with_suffix(".status").write_text(
            "BBWM0123456789 standardUser=True exit=0"
        )
        self.start = {
            "event": "start",
            "tag": "run",
            "browser": "example",
            "version": "1",
            "mode": "https",
            "phase": "filtered",
        }
        self.finish()
        self.events = [
            {
                "kind": "origin",
                "host": "allow.bbqual.test",
                "token": "run-" + name,
                "protocol": "HTTP/2.0",
                "sni": "allow.bbqual.test",
                "connection": "tcp-1",
            }
            for name in ("first", "image")
        ]

    def finish(self, *observations):
        events = [self.start, *observations, {"event": "pass"}]
        self.log.write_text("".join(json.dumps(event) + "\n" for event in events))

    def test_allowed_and_blocked(self):
        self.assertEqual(
            qualify(self.log, self.events)["received"], {"first": 1, "image": 1}
        )

    def test_address_family(self):
        expected = ipaddress.ip_address("fd42:bb:16::10")
        for event in self.events:
            event["address"] = "fd42:bb:16:0::10"
        qualify(self.log, self.events, origin_address=expected)
        for wrong in ("192.0.2.1", "fd42:bb:16::11", None):
            self.events[0]["address"] = wrong
            with self.assertRaisesRegex(ValueError, "Expected origin address"):
                qualify(self.log, self.events, origin_address=expected)

    def test_unexpected_excluded_receipt(self):
        with self.assertRaisesRegex(ValueError, "Incorrect server receipts"):
            qualify(
                self.log,
                self.events
                + [dict(self.events[0], host="deny.bbqual.test", token="run-second")],
            )

    def test_missing_allowed_image(self):
        with self.assertRaisesRegex(ValueError, "Incorrect server receipts"):
            qualify(self.log, self.events[:1])

    def test_http_upgraded_to_https(self):
        self.start["mode"] = "http"
        self.finish()
        with self.assertRaisesRegex(ValueError, "Unexpected transport"):
            qualify(self.log, self.events)

    def test_filtered_receipt_on_unapproved_handshake(self):
        self.events[0]["sni"] = "deny.bbqual.test"
        with self.assertRaisesRegex(ValueError, "Unapproved TLS handshake name"):
            qualify(self.log, self.events)

    def test_missing_positive_baseline(self):
        self.start["phase"] = "baseline"
        self.finish()
        with self.assertRaisesRegex(ValueError, "Incorrect server receipts"):
            qualify(self.log, self.events)

    def test_labelled_clear_sni_needs_handshake_evidence(self):
        self.start["mode"] = "clear-sni"
        self.finish()
        with self.assertRaisesRegex(ValueError, "recorded handshake"):
            qualify(self.log, self.events)
        hello = {"kind": "hello", "connection": "tcp-1", "ech_extension": False}
        self.assertEqual(
            qualify(self.log, self.events + [hello])["ech_extension"], [False]
        )
        with self.assertRaisesRegex(ValueError, "recorded handshake"):
            qualify(self.log, self.events + [dict(hello, ech_extension=True)])

    def test_ordinary_browser_ech_regression(self):
        hello = dict(kind="hello", connection="tcp-1", ech_extension=True)
        (self.root / "session.txt").write_text(
            "time START run 1\ntime CLEAN user=False directory=False profile=False\n"
        )
        results, errors = verify(self.root, self.events + [hello], require_ech_offer=True)
        self.assertEqual(errors, [])
        self.assertEqual(results[0]["ech_extension"], [True])
        for observations in ([], [dict(hello, ech_extension=False)]):
            with self.assertRaisesRegex(ValueError, "recorded ECH offer"):
                qualify(self.log, self.events + observations, require_ech_offer=True)

    def test_reuse_needs_shared_connection_and_cross_origin_control(self):
        self.start.update(mode="reuse", phase="baseline")
        image = dict(event="image", token="second", host="deny.bbqual.test", size="1x1")
        self.finish(image)
        excluded = dict(self.events[0], host="deny.bbqual.test", token="run-second", path="/pixel.png")
        events = [self.events[0], excluded, self.events[1]]
        self.assertTrue(qualify(self.log, events)["authority_differs_from_sni"])
        excluded["connection"] = "tcp-2"
        with self.assertRaisesRegex(ValueError, "one HTTP/2"):
            qualify(self.log, events)
        self.start["phase"] = "filtered"
        self.finish()
        with self.assertRaisesRegex(ValueError, "cross-origin image result"):
            qualify(self.log, self.events)
        self.finish(dict(image, size="error"))
        qualify(self.log, self.events)
        with self.assertRaisesRegex(ValueError, "Incorrect server receipts"):
            qualify(self.log, events)

    def test_ech_policy_needs_server_confirmation_in_both_phases(self):
        for phase in ("baseline", "filtered"):
            self.start.update(mode="ech-policy", phase=phase)
            self.finish()
            accepted = phase == "baseline"
            events = [dict(event, ech_accepted=accepted) for event in self.events]
            qualify(self.log, events)
            for invalid in (self.events, [dict(event, ech_accepted=not accepted) for event in self.events]):
                with self.assertRaisesRegex(ValueError, "ECH acceptance"):
                    qualify(self.log, invalid)

    def test_empty_session(self):
        (self.root / "session.txt").write_text("CLEAN user=False directory=False")
        with self.assertRaisesRegex(ValueError, "No browser runs"):
            verify(self.root, self.events)


if __name__ == "__main__":
    unittest.main()
