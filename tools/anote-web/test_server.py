#!/usr/bin/env python3
"""Checks for the desktop companion that do not need WebDAV."""

from __future__ import annotations

import json
import shutil
import subprocess
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer
from pathlib import Path

import server


class CompanionSecurityTest(unittest.TestCase):
    def test_default_bind_is_loopback(self) -> None:
        self.assertEqual(server.DEFAULT_HOST, "127.0.0.1")

    def test_loopback_does_not_require_a_token(self) -> None:
        self.assertFalse(server.host_requires_token("127.0.0.1"))
        self.assertFalse(server.host_requires_token("localhost"))
        self.assertFalse(server.host_requires_token("::1"))

    def test_lan_bind_requires_a_token(self) -> None:
        self.assertTrue(server.host_requires_token("0.0.0.0"))
        self.assertTrue(server.host_requires_token("192.168.1.20"))

    def test_token_compare_rejects_different_lengths(self) -> None:
        self.assertFalse(server.tokens_match("short", "much-longer-token"))
        self.assertTrue(server.tokens_match("same-token", "same-token"))
        self.assertFalse(server.tokens_match("same-token", "Same-token"))


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: ANN001
        return None


class CompanionHandlerTest(unittest.TestCase):
    def setUp(self) -> None:
        self._saved = (
            server.STATE.auth_required,
            server.STATE.session_token,
            server.STATE.connected,
        )
        self.httpd = ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)
        self.thread.start()
        host, port = self.httpd.server_address
        self.base = f"http://{host}:{port}"

    def tearDown(self) -> None:
        self.httpd.shutdown()
        self.httpd.server_close()
        self.thread.join(timeout=5)
        server.STATE.auth_required, server.STATE.session_token, server.STATE.connected = self._saved

    def test_loopback_page_lists_bookmarks_and_edits(self) -> None:
        server.STATE.auth_required = False
        page = urllib.request.urlopen(self.base + "/", timeout=5).read().decode("utf-8")
        self.assertIn("Bookmarks", page)
        self.assertIn("Save new note", page)
        self.assertIn('window.ANOTE_TOKEN = "";', page)
        self.assertNotIn("%%ANOTE_TOKEN_JS%%", page)
        script = page.split("<script>", 1)[1].split("</script>", 1)[0]
        node = shutil.which("node")
        if node:
            with tempfile.TemporaryDirectory() as tmp:
                path = Path(tmp) / "page.js"
                path.write_text(script, encoding="utf-8")
                subprocess.run([node, "--check", str(path)], check=True)

    def test_token_gate(self) -> None:
        token = "companion-test-token"
        server.STATE.auth_required = True
        server.STATE.session_token = token
        opener = urllib.request.build_opener(NoRedirect)

        with self.assertRaises(urllib.error.HTTPError) as blocked:
            urllib.request.urlopen(self.base + "/api/status", timeout=5)
        self.assertEqual(blocked.exception.code, 401)

        with self.assertRaises(urllib.error.HTTPError) as redirected:
            opener.open(self.base + "/?token=" + token, timeout=5)
        self.assertEqual(redirected.exception.code, 302)
        self.assertIn(server.SESSION_COOKIE + "=" + token, redirected.exception.headers.get("Set-Cookie", ""))

        request = urllib.request.Request(self.base + "/api/status")
        request.add_header("X-Anote-Token", token)
        status = json.loads(urllib.request.urlopen(request, timeout=5).read().decode("utf-8"))
        self.assertIn("bookmarks", status)
        self.assertNotIn("session_token", status)

    def test_note_edit_requires_a_loaded_repository(self) -> None:
        server.STATE.auth_required = False
        server.STATE.connected = False
        request = urllib.request.Request(
            self.base + "/api/note",
            data=b'{"html":"<p>hello</p>"}',
            method="POST",
        )
        request.add_header("Content-Type", "application/json")
        with self.assertRaises(urllib.error.HTTPError) as rejected:
            urllib.request.urlopen(request, timeout=5)
        self.assertEqual(rejected.exception.code, 400)
        body = json.loads(rejected.exception.read().decode("utf-8"))
        self.assertIn("Not connected", body["error"])


if __name__ == "__main__":
    unittest.main()
