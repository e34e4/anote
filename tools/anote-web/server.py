#!/usr/bin/env python3
"""Desktop companion for aNote's encrypted WebDAV repository.

Binds to 127.0.0.1 unless ANOTE_WEB_HOST says otherwise. A non-loopback bind
requires a session token. Notes and clipboard can be edited; the save path
merges with a fresh download through NoteRepositoryMerger before PUT.
"""

from __future__ import annotations

import base64
import json
import os
import secrets
import shutil
import subprocess
import tempfile
import threading
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urljoin, urlparse

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 8787
SESSION_COOKIE = "anote_web_session"
# Public defaults stay blank. Personal values live in gitignored local.json.
DEFAULT_WEBDAV_URL = ""
DEFAULT_USERNAME = ""
DEFAULT_REMOTE_FILE = "silentnotes_repository.silentnotes"
ROOT = Path(__file__).resolve().parent
DECRYPT_DIR = ROOT / "decrypt"
LOCAL_CONFIG_PATH = ROOT / "local.json"


def load_local_config() -> dict[str, Any]:
    if not LOCAL_CONFIG_PATH.is_file():
        return {}
    try:
        data = json.loads(LOCAL_CONFIG_PATH.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except Exception:  # noqa: BLE001
        return {}


def save_local_config(state: "AppState") -> None:
    payload = {
        "webdav_url": state.webdav_url,
        "username": state.username,
        "password": state.password,
        "remote_file": state.remote_file,
        "transfer_code": state.transfer_code,
    }
    if state.session_token:
        payload["session_token"] = state.session_token
    LOCAL_CONFIG_PATH.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def host_requires_token(host: str) -> bool:
    """Loopback serves without a token. Every other bind requires one."""
    name = (host or "").strip().lower()
    if name in {"127.0.0.1", "localhost", "::1"}:
        return False
    if name.startswith("127."):
        return False
    return True


def tokens_match(presented: str, expected: str) -> bool:
    if not presented or not expected or len(presented) != len(expected):
        return False
    return secrets.compare_digest(presented, expected)


def cookie_value(header: str | None, name: str) -> str:
    if not header:
        return ""
    prefix = name + "="
    for part in header.split(";"):
        item = part.strip()
        if item.startswith(prefix):
            return item[len(prefix) :]
    return ""


class AppState:
    def __init__(self) -> None:
        local = load_local_config()
        self.lock = threading.Lock()
        self.webdav_url = str(local.get("webdav_url") or DEFAULT_WEBDAV_URL).strip()
        self.username = str(local.get("username") or DEFAULT_USERNAME).strip()
        self.password = str(local.get("password") or "").strip()
        self.remote_file = str(local.get("remote_file") or DEFAULT_REMOTE_FILE).strip()
        self.transfer_code = str(local.get("transfer_code") or "").strip()
        self.connected = False
        self.last_refresh = None
        self.last_error = None
        self.repository_id = None
        self.revision = None
        self.session_token = str(local.get("session_token") or "").strip()
        self.auth_required = False
        self.notes: list[dict[str, Any]] = []
        self.clipboard: list[dict[str, Any]] = []
        self.contacts: list[dict[str, Any]] = []
        self.bookmarks: list[dict[str, Any]] = []
        self.cipher = b""
        self.etag: str | None = None

    def snapshot(self) -> dict[str, Any]:
        with self.lock:
            return {
                "connected": self.connected,
                "webdav_url": self.webdav_url,
                "username": self.username,
                "remote_file": self.remote_file,
                "has_password": bool(self.password),
                "has_transfer_code": bool(self.transfer_code),
                "last_refresh": self.last_refresh,
                "last_error": self.last_error,
                "repository_id": self.repository_id,
                "revision": self.revision,
                "auth_required": self.auth_required,
                "note_count": len(self.notes),
                "clipboard_count": len(self.clipboard),
                "contact_count": len(self.contacts),
                "bookmark_count": len(self.bookmarks),
                "notes": list(self.notes),
                "clipboard": list(self.clipboard),
                "contacts": list(self.contacts),
                "bookmarks": list(self.bookmarks),
            }


STATE = AppState()


def utc_now() -> str:
    import time

    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


def join_webdav(base_url: str, remote_file: str) -> tuple[str | None, str | None]:
    """Build an absolute WebDAV file URL. Returns (url, error)."""
    base = (base_url or "").strip()
    remote = (remote_file or "").strip().lstrip("/")
    if not base:
        return None, "WebDAV URL is empty"
    parsed = urlparse(base)
    if parsed.scheme not in ("http", "https") or not parsed.netloc:
        return None, (
            f"WebDAV URL must be absolute (https://…), got {base!r}. "
            "Check the WebDAV URL field was not overwritten by browser autofill."
        )
    if "/webdav" not in (parsed.path or "").lower():
        return None, (
            f"WebDAV URL should contain /webdav/, got {base!r}. "
            "Example: https://your-host.example/webdav/"
        )
    if not remote:
        return None, "Repository file name is empty"
    # If remote_file is already an absolute URL, use it directly.
    remote_parsed = urlparse(remote)
    if remote_parsed.scheme in ("http", "https"):
        return remote, None
    joined = urljoin(base if base.endswith("/") else base + "/", remote)
    joined_parsed = urlparse(joined)
    if joined_parsed.scheme not in ("http", "https") or not joined_parsed.netloc:
        return None, f"Could not build a valid URL from {base!r} + {remote!r}"
    return joined, None


def basic_auth_header(username: str, password: str) -> str:
    token = base64.b64encode(f"{username}:{password}".encode("utf-8")).decode("ascii")
    return f"Basic {token}"


def download_repository() -> tuple[bytes | None, str | None, str | None]:
    """Returns (cipher, etag, error)."""
    with STATE.lock:
        if not STATE.connected or not STATE.password:
            return None, None, "Not connected"
        url, url_err = join_webdav(STATE.webdav_url, STATE.remote_file)
        username = STATE.username
        password = STATE.password

    if url_err:
        return None, None, url_err
    assert url is not None

    req = urllib.request.Request(url, method="GET")
    req.add_header("Authorization", basic_auth_header(username, password))
    req.add_header("Accept", "application/octet-stream, */*")
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            return resp.read(), resp.headers.get("ETag"), None
    except urllib.error.HTTPError as exc:
        return None, None, format_http_error(exc, url)
    except Exception as exc:  # noqa: BLE001
        return None, None, str(exc)


def format_http_error(exc: urllib.error.HTTPError, url: str) -> str:
    reason = (exc.reason or "").strip()
    if exc.code == 401:
        with STATE.lock:
            user = STATE.username or "(empty)"
        return (
            f"HTTP 401 Unauthorized for {url} as user {user!r}. "
            "Keenetic rejected Basic auth — wrong WebDAV username or password "
            "(this is not the transfer code)."
        )
    if exc.code == 404:
        return f"HTTP 404 Not Found for {url} — check the repository file name."
    # Avoid dumping HTML error pages into the UI.
    body = ""
    try:
        body = exc.read().decode("utf-8", errors="replace")
    except Exception:  # noqa: BLE001
        body = ""
    if "<" in body:
        body = reason or "see server logs"
    else:
        body = (body or reason)[:160]
    return f"HTTP {exc.code}: {body}"


def find_decrypt_dll() -> Path | None:
    for cfg in ("Release", "Debug"):
        for tfm in ("net10.0", "net9.0"):
            candidate = DECRYPT_DIR / "bin" / cfg / tfm / "AnoteDecrypt.dll"
            if candidate.is_file():
                return candidate
    return None


def ensure_decrypt_built() -> str | None:
    if find_decrypt_dll() is not None:
        return None
    try:
        subprocess.run(
            ["dotnet", "build", "-c", "Release", "-v", "q"],
            cwd=str(DECRYPT_DIR),
            check=True,
            capture_output=True,
            text=True,
            timeout=180,
        )
    except Exception as exc:  # noqa: BLE001
        return f"Could not build decrypt helper: {exc}"
    if find_decrypt_dll() is None:
        return "Decrypt helper DLL not found after build"
    return None


def decrypt_repository(cipher: bytes, transfer_code: str) -> tuple[dict[str, Any] | None, str | None]:
    err = ensure_decrypt_built()
    if err:
        return None, err
    dll = find_decrypt_dll()
    assert dll is not None
    try:
        proc = subprocess.run(
            ["dotnet", str(dll), "--file", "-", "--code", transfer_code],
            input=cipher,
            capture_output=True,
            timeout=120,
        )
    except Exception as exc:  # noqa: BLE001
        return None, str(exc)

    if proc.returncode != 0:
        msg = (proc.stderr or proc.stdout or b"").decode("utf-8", errors="replace").strip()
        return None, msg or f"decrypt exited {proc.returncode}"

    try:
        payload = json.loads(proc.stdout.decode("utf-8"))
    except Exception as exc:  # noqa: BLE001
        return None, f"Invalid decrypt JSON: {exc}"
    if not isinstance(payload, dict) or not payload.get("ok"):
        return None, "Decrypt helper returned unexpected payload"
    return payload, None


def copy_to_linux_clipboard(text: str) -> str | None:
    if not text:
        return "Empty text"
    helpers = []
    if shutil.which("wl-copy"):
        helpers.append(["wl-copy", "--"])
    if shutil.which("xclip"):
        helpers.append(["xclip", "-selection", "clipboard"])
    if shutil.which("xsel"):
        helpers.append(["xsel", "--clipboard", "--input"])
    if not helpers:
        return "No wl-copy/xclip/xsel found"
    last_err = None
    for cmd in helpers:
        try:
            subprocess.run(cmd, input=text.encode("utf-8"), check=True, timeout=5)
            return None
        except Exception as exc:  # noqa: BLE001
            last_err = str(exc)
    return last_err


def refresh_now() -> str | None:
    with STATE.lock:
        if not STATE.connected:
            return "Not connected"
        code = STATE.transfer_code

    if not code:
        return "Transfer code required"

    cipher, etag, err = download_repository()
    if err:
        with STATE.lock:
            STATE.last_error = err
            STATE.last_refresh = utc_now()
        return err
    assert cipher is not None

    payload, err = decrypt_repository(cipher, code)
    if err:
        with STATE.lock:
            STATE.last_error = err
            STATE.last_refresh = utc_now()
        return err
    assert payload is not None

    with STATE.lock:
        STATE.cipher = cipher
        STATE.etag = etag
        STATE.repository_id = payload.get("repository_id")
        STATE.revision = payload.get("revision")
        STATE.notes = payload.get("notes") or []
        STATE.clipboard = payload.get("clipboard") or []
        STATE.contacts = payload.get("contacts") or []
        STATE.bookmarks = payload.get("bookmarks") or []
        STATE.last_error = None
        STATE.last_refresh = utc_now()
    return None


def upload_repository(cipher: bytes, etag: str | None) -> tuple[str | None, str | None, bool]:
    """PUT cipher. Returns (new etag, error, conflict)."""
    with STATE.lock:
        if not STATE.connected or not STATE.password:
            return None, "Not connected", False
        url, url_err = join_webdav(STATE.webdav_url, STATE.remote_file)
        username = STATE.username
        password = STATE.password

    if url_err:
        return None, url_err, False
    assert url is not None

    req = urllib.request.Request(url, data=cipher, method="PUT")
    req.add_header("Authorization", basic_auth_header(username, password))
    req.add_header("Content-Type", "application/octet-stream")
    if etag:
        req.add_header("If-Match", etag)
    try:
        with urllib.request.urlopen(req, timeout=120) as resp:
            return resp.headers.get("ETag"), None, False
    except urllib.error.HTTPError as exc:
        conflict = exc.code in (409, 412)
        return None, format_http_error(exc, url), conflict
    except Exception as exc:  # noqa: BLE001
        return None, str(exc), False


def merge_edit(baseline: bytes, remote: bytes, edit: dict[str, Any]) -> tuple[bytes | None, str | None]:
    err = ensure_decrypt_built()
    if err:
        return None, err
    dll = find_decrypt_dll()
    assert dll is not None
    with STATE.lock:
        code = STATE.transfer_code
    if not code:
        return None, "Transfer code required"

    with tempfile.TemporaryDirectory(prefix="anote-web-") as tmp:
        root = Path(tmp)
        baseline_path = root / "baseline.bin"
        remote_path = root / "remote.bin"
        edit_path = root / "edit.json"
        baseline_path.write_bytes(baseline)
        remote_path.write_bytes(remote)
        edit_path.write_text(json.dumps(edit), encoding="utf-8")
        try:
            proc = subprocess.run(
                [
                    "dotnet",
                    str(dll),
                    "--apply",
                    "--code",
                    code,
                    "--baseline",
                    str(baseline_path),
                    "--remote",
                    str(remote_path),
                    "--edit",
                    str(edit_path),
                ],
                capture_output=True,
                timeout=180,
            )
        except Exception as exc:  # noqa: BLE001
            return None, str(exc)

    if proc.returncode != 0 or not proc.stdout:
        msg = (proc.stderr or proc.stdout or b"").decode("utf-8", errors="replace").strip()
        return None, msg or f"merge exited {proc.returncode}"
    return proc.stdout, None


def remember_payload(cipher: bytes, etag: str | None, payload: dict[str, Any]) -> None:
    with STATE.lock:
        STATE.cipher = cipher
        STATE.etag = etag
        STATE.repository_id = payload.get("repository_id")
        STATE.revision = payload.get("revision")
        STATE.notes = payload.get("notes") or []
        STATE.clipboard = payload.get("clipboard") or []
        STATE.contacts = payload.get("contacts") or []
        STATE.bookmarks = payload.get("bookmarks") or []
        STATE.last_error = None
        STATE.last_refresh = utc_now()


def save_edit(edit: dict[str, Any]) -> str | None:
    """Merge the edit with a fresh download, then PUT. One retry on a mid-air collision."""
    with STATE.lock:
        if not STATE.connected:
            return "Not connected"
        baseline = STATE.cipher
        code = STATE.transfer_code
    if not baseline:
        return "Refresh the repository before editing"
    if not code:
        return "Transfer code required"

    remote, etag, err = download_repository()
    if err:
        return err
    assert remote is not None

    merged, err = merge_edit(baseline, remote, edit)
    if err:
        return err
    assert merged is not None

    new_etag, err, conflict = upload_repository(merged, etag)
    if conflict:
        remote, etag, err = download_repository()
        if err:
            return err
        assert remote is not None
        merged, err = merge_edit(baseline, remote, edit)
        if err:
            return err
        assert merged is not None
        new_etag, err, conflict = upload_repository(merged, etag)
    if err:
        return err

    payload, err = decrypt_repository(merged, code)
    if err:
        return "Saved, but the merged repository could not be read back: " + err
    assert payload is not None
    remember_payload(merged, new_etag, payload)
    return None


INDEX_HTML = """<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>aNote web</title>
  <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
  <style>
    :root {
      --bg: #12160f;
      --panel: #1b2318;
      --ink: #e7efe3;
      --muted: #97a891;
      --accent: #7cb87a;
      --line: #2c3a28;
      --danger: #d27a6a;
      --mono: "IBM Plex Mono", ui-monospace, monospace;
      --sans: "IBM Plex Sans", "Segoe UI", sans-serif;
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      min-height: 100vh;
      font-family: var(--sans);
      color: var(--ink);
      background:
        radial-gradient(1100px 520px at 8% -8%, #243522 0%, transparent 55%),
        radial-gradient(800px 420px at 100% 0%, #1c2a30 0%, transparent 50%),
        var(--bg);
    }
    main { max-width: 980px; margin: 0 auto; padding: 2rem 1.2rem 4rem; }
    h1 { font-size: clamp(2rem, 4.5vw, 3rem); letter-spacing: -0.04em; margin: 0 0 0.3rem; }
    .tagline { color: var(--muted); margin: 0 0 1.4rem; }
    form, .status, .tabs, .panel {
      background: color-mix(in srgb, var(--panel) 92%, black);
      border: 1px solid var(--line);
      border-radius: 14px;
      padding: 1rem 1.1rem;
      margin-bottom: 1rem;
    }
    label { display: block; font-size: 0.85rem; color: var(--muted); margin: 0.55rem 0 0.25rem; }
    input[type=text], input[type=password] {
      width: 100%;
      padding: 0.65rem 0.75rem;
      border-radius: 8px;
      border: 1px solid var(--line);
      background: #0d120c;
      color: var(--ink);
      font-family: var(--mono);
      font-size: 0.92rem;
    }
    .row { display: flex; gap: 0.7rem; flex-wrap: wrap; align-items: center; margin-top: 0.9rem; }
    button {
      border: 0; border-radius: 999px; padding: 0.55rem 1rem;
      background: var(--accent); color: #0d160c; font-weight: 650; cursor: pointer;
    }
    button.secondary { background: transparent; color: var(--ink); border: 1px solid var(--line); }
    button.tab {
      background: transparent; color: var(--muted); border: 1px solid transparent; border-radius: 999px;
    }
    button.tab.active { color: var(--ink); border-color: var(--line); background: #10160f; }
    .status dl { display: grid; grid-template-columns: 8.5rem 1fr; gap: 0.35rem 0.75rem; margin: 0; }
    .status dt { color: var(--muted); }
    .status dd { margin: 0; font-family: var(--mono); font-size: 0.9rem; word-break: break-word; }
    .err { color: var(--danger); }
    .item { border-top: 1px solid var(--line); padding: 0.85rem 0; cursor: pointer; }
    .item:first-child { border-top: 0; }
    .item:hover { color: var(--accent); }
    .meta { color: var(--muted); font-size: 0.78rem; font-family: var(--mono); margin-bottom: 0.35rem; }
    .text { white-space: pre-wrap; word-break: break-word; line-height: 1.4; }
    .empty { color: var(--muted); }
    .note-view { display: none; }
    .note-view.open { display: block; }
    .note-html {
      margin-top: 0.75rem; padding: 0.9rem; border: 1px solid var(--line); border-radius: 10px;
      background: #0e140d; max-height: 55vh; overflow: auto;
    }
    .note-html img { max-width: 100%; }
    .locked { color: var(--muted); font-style: italic; }
    textarea.editor {
      width: 100%; min-height: 9rem; margin-top: 0.6rem; padding: 0.7rem;
      border-radius: 8px; border: 1px solid var(--line); background: #0d120c;
      color: var(--ink); font-family: var(--mono); font-size: 0.88rem;
    }
    .backlinks { margin-top: 0.7rem; color: var(--muted); font-size: 0.85rem; }
    .backlinks button { margin: 0.2rem 0.35rem 0 0; }
    a.bookmark { color: var(--accent); }
  </style>
</head>
<body>
  <main>
    <h1>aNote web</h1>
    <p class="tagline">Notes, Clip, Contacts and Bookmarks from WebDAV. Edits merge before they are saved.</p>

    <form id="connect-form" autocomplete="off">
      <label for="webdav_url">WebDAV URL</label>
      <div class="row" style="margin-top:0">
        <input id="webdav_url" name="anote_webdav_url" type="text" spellcheck="false"
          style="flex:1 1 16rem" placeholder="https://your-host.example/webdav/" value="" />
        <button type="button" class="secondary" id="edit_url">Edit URL</button>
      </div>
      <label for="username">Username</label>
      <input id="username" name="anote_webdav_user" type="text" autocomplete="off" spellcheck="false" placeholder="WebDAV username" />
      <label for="password">WebDAV password (share password — not the transfer code)</label>
      <input id="password" name="anote_webdav_pass" type="password" autocomplete="off" />
      <label for="remote_file">Repository file</label>
      <input id="remote_file" name="anote_repo_file" type="text" spellcheck="false"
        value="silentnotes_repository.silentnotes" />
      <label for="transfer_code">Transfer code (16 chars from aNote; spaces OK)</label>
      <input id="transfer_code" name="anote_transfer_code" type="text" autocomplete="off" spellcheck="false" />
      <div class="row">
        <button type="submit">Connect &amp; load</button>
        <button type="button" class="secondary" id="refresh">Refresh</button>
        <button type="button" class="secondary" id="disconnect">Disconnect</button>
      </div>
    </form>

    <section class="status" id="status"></section>

    <div class="tabs row" style="margin-top:0">
      <button type="button" class="tab active" data-tab="notes">Notes</button>
      <button type="button" class="tab" data-tab="clipboard">Clip</button>
      <button type="button" class="tab" data-tab="bookmarks">Bookmarks</button>
      <button type="button" class="tab" data-tab="contacts">Contacts</button>
    </div>

    <section class="panel" id="panel-notes"><div class="empty">Connect to load notes.</div></section>
    <section class="panel" id="panel-clipboard" hidden><div class="empty">No clips.</div></section>
    <section class="panel" id="panel-bookmarks" hidden><div class="empty">No bookmarks.</div></section>
    <section class="panel" id="panel-contacts" hidden><div class="empty">No contacts.</div></section>
  </main>
  <script>
    const $ = (id) => document.getElementById(id);
    window.ANOTE_TOKEN = %%ANOTE_TOKEN_JS%%;
    let formSeeded = false;
    let current = null;
    let activeTab = "notes";

    async function api(path, opts) {
      opts = opts || {};
      opts.headers = Object.assign({}, opts.headers || {});
      if (window.ANOTE_TOKEN) opts.headers["X-Anote-Token"] = window.ANOTE_TOKEN;
      const res = await fetch(path, opts);
      const data = await res.json();
      if (!res.ok) throw new Error(data.error || res.statusText);
      return data;
    }

    function fillForm(s) {
      $("webdav_url").value = s.webdav_url || "";
      $("webdav_url").readOnly = !!s.webdav_url;
      $("username").value = s.username || "";
      $("remote_file").value = s.remote_file || "silentnotes_repository.silentnotes";
      // Never wipe secrets the user is typing; show placeholders only.
      if (!$("password").value && s.has_password) $("password").placeholder = "(saved locally)";
      if (!$("transfer_code").value && s.has_transfer_code) $("transfer_code").placeholder = "(saved locally)";
    }

    function renderStatus(s) {
      $("status").innerHTML = `
        <dl>
          <dt>connected</dt><dd>${s.connected ? "yes" : "no"}</dd>
          <dt>notes / clip / bookmarks</dt><dd>${s.note_count} / ${s.clipboard_count} / ${s.bookmark_count || 0}</dd>
          <dt>revision</dt><dd>${escapeHtml(s.revision || "—")}</dd>
          <dt>last refresh</dt><dd>${escapeHtml(s.last_refresh || "—")}</dd>
          <dt>error</dt><dd class="${s.last_error ? "err" : ""}">${escapeHtml(s.last_error || "—")}</dd>
        </dl>`;
    }

    function setTab(name) {
      activeTab = name;
      document.querySelectorAll("button.tab").forEach((b) => {
        b.classList.toggle("active", b.dataset.tab === name);
      });
      $("panel-notes").hidden = name !== "notes";
      $("panel-clipboard").hidden = name !== "clipboard";
      $("panel-bookmarks").hidden = name !== "bookmarks";
      $("panel-contacts").hidden = name !== "contacts";
    }

    function noteComposer() {
      return `<div class="item" style="cursor:default">
        <div class="meta">new note</div>
        <textarea class="editor" id="new-note" placeholder="HTML for a new note"></textarea>
        <div class="row"><button type="button" id="save-new-note">Save new note</button></div>
      </div>`;
    }

    function fillNote(view, note) {
      if (note.locked) {
        view.innerHTML = '<div class="locked">This note is in a safe and stays locked.</div>';
        return;
      }
      view.innerHTML = '<div class="note-html"></div><textarea class="editor"></textarea><div class="row"><button type="button" class="save-note">Save note</button></div><div class="backlinks"></div>';
      view.querySelector(".note-html").innerHTML = note.html || "";
      view.querySelector("textarea").value = note.html || "";
      const links = note.backlinks || [];
      const box = view.querySelector(".backlinks");
      if (!links.length) {
        box.textContent = "No backlinks.";
      } else {
        box.textContent = "Backlinks: ";
        links.forEach((link) => {
          const button = document.createElement("button");
          button.type = "button";
          button.className = "secondary";
          button.textContent = link.title || "(note)";
          button.addEventListener("click", (ev) => {
            ev.stopPropagation();
            openNoteById(link.id);
          });
          box.appendChild(button);
        });
      }
      view.querySelector(".save-note").addEventListener("click", async (ev) => {
        ev.stopPropagation();
        try {
          const saved = await api("/api/note", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ id: note.id, html: view.querySelector("textarea").value }),
          });
          render(saved);
        } catch (err) {
          alert(err.message || String(err));
        }
      });
    }

    function renderNotes(notes) {
      const panel = $("panel-notes");
      const sorted = [...(notes || [])].sort((a, b) => (b.pinned === true) - (a.pinned === true));
      const rows = sorted.map((n, i) => `
        <div class="item" data-idx="${i}">
          <div class="meta">${n.pinned ? "pinned · " : ""}${n.locked ? "locked · " : ""}${(n.tags || []).join(", ") || "untagged"} · ${(n.id || "").slice(0, 8)}</div>
          <div class="text">${escapeHtml(n.title || "(note)")}</div>
          <div class="note-view" id="note-view-${i}"></div>
        </div>`).join("");
      panel.innerHTML = noteComposer() + (rows || '<div class="empty">No notes.</div>');
      $("save-new-note").addEventListener("click", async (ev) => {
        ev.stopPropagation();
        const html = $("new-note").value;
        if (!html.trim()) return;
        try {
          render(await api("/api/note", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ html }),
          }));
        } catch (err) {
          alert(err.message || String(err));
        }
      });
      [...panel.querySelectorAll(".item[data-idx]")].forEach((el) => {
        const idx = Number(el.dataset.idx);
        el.addEventListener("click", (ev) => {
          if (ev.target.closest(".note-view")) return;
          const view = $("note-view-" + idx);
          const open = view.classList.toggle("open");
          if (!open) { view.innerHTML = ""; return; }
          fillNote(view, sorted[idx]);
        });
      });
    }

    function openNoteById(id) {
      const notes = (current && current.notes) || [];
      const sorted = [...notes].sort((a, b) => (b.pinned === true) - (a.pinned === true));
      const idx = sorted.findIndex((note) => note.id === id);
      if (idx < 0) return;
      setTab("notes");
      const view = $("note-view-" + idx);
      if (!view) return;
      if (!view.classList.contains("open")) {
        view.classList.add("open");
        fillNote(view, sorted[idx]);
      }
      view.scrollIntoView({ block: "nearest" });
    }

    function renderClipboard(items) {
      const panel = $("panel-clipboard");
      const rows = (items || []).map((it, i) => `
        <div class="item" style="cursor:default" data-idx="${i}">
          <div class="meta">${escapeHtml(it.created_utc || "")} · ${escapeHtml((it.id || "").slice(0, 8))}</div>
          <div class="text"></div>
          <textarea class="editor"></textarea>
          <div class="row">
            <button type="button" data-act="copy">Copy</button>
            <button type="button" data-act="save">Save</button>
            <button type="button" class="secondary" data-act="delete">Delete</button>
          </div>
        </div>`).join("");
      panel.innerHTML = `<div class="item" style="cursor:default">
          <div class="meta">new clip</div>
          <textarea class="editor" id="new-clip" placeholder="Text to store in the clipboard history"></textarea>
          <div class="row"><button type="button" id="save-new-clip">Save new clip</button></div>
        </div>` + (rows || '<div class="empty">No clipboard items in the repository.</div>');
      $("save-new-clip").addEventListener("click", async () => {
        const text = $("new-clip").value;
        if (!text) return;
        try {
          render(await api("/api/clipboard", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ text }),
          }));
        } catch (err) {
          alert(err.message || String(err));
        }
      });
      [...panel.querySelectorAll(".item[data-idx]")].forEach((el) => {
        const item = items[Number(el.dataset.idx)];
        el.querySelector(".text").textContent = item.text || "";
        el.querySelector("textarea").value = item.text || "";
        el.querySelector('[data-act="copy"]').addEventListener("click", async () => {
          await api("/api/copy", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ text: el.querySelector("textarea").value || "" }),
          });
        });
        el.querySelector('[data-act="save"]').addEventListener("click", async () => {
          try {
            render(await api("/api/clipboard", {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify({ id: item.id, text: el.querySelector("textarea").value }),
            }));
          } catch (err) {
            alert(err.message || String(err));
          }
        });
        el.querySelector('[data-act="delete"]').addEventListener("click", async () => {
          try {
            render(await api("/api/clipboard", {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify({ id: item.id, deleted: true }),
            }));
          } catch (err) {
            alert(err.message || String(err));
          }
        });
      });
    }

    function renderBookmarks(items) {
      const panel = $("panel-bookmarks");
      if (!items || !items.length) {
        panel.innerHTML = '<div class="empty">No bookmarks in the repository.</div>';
        return;
      }
      panel.innerHTML = items.map((b) => {
        const url = b.url || "";
        const href = url.startsWith("https://") || url.startsWith("http://") ? url : "";
        const link = href
          ? `<a class="bookmark" href="${escapeHtml(href)}" target="_blank" rel="noopener">${escapeHtml(url)}</a>`
          : escapeHtml(url || "no url");
        return `<div class="item" style="cursor:default">
          <div class="text">${escapeHtml(b.title || url || "(bookmark)")}</div>
          <div class="meta">${link}</div>
          ${b.quote ? `<div class="text">${escapeHtml(b.quote)}</div>` : ""}
          ${b.note ? `<div class="meta">${escapeHtml(b.note)}</div>` : ""}
        </div>`;
      }).join("");
    }

    function renderContacts(items) {
      const panel = $("panel-contacts");
      if (!items || !items.length) {
        panel.innerHTML = '<div class="empty">No contacts.</div>';
        return;
      }
      panel.innerHTML = items.map((c) => `
        <div class="item" style="cursor:default">
          <div class="text">${escapeHtml(c.name || "(unnamed)")}</div>
          <div class="meta">${(c.phones || []).map(escapeHtml).join(" · ") || "no phone"}</div>
        </div>`).join("");
    }

    function escapeHtml(s) {
      return String(s).replace(/[&<>"']/g, (ch) => ({
        "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
      })[ch]);
    }

    function render(s) {
      current = s;
      renderStatus(s);
      renderNotes(s.notes || []);
      renderClipboard(s.clipboard || []);
      renderBookmarks(s.bookmarks || []);
      renderContacts(s.contacts || []);
      setTab(activeTab);
    }

    async function refresh(seedForm = false) {
      const s = await api("/api/status");
      if (seedForm || !formSeeded) {
        fillForm(s);
        formSeeded = true;
      }
      render(s);
    }

    $("edit_url").addEventListener("click", () => {
      const input = $("webdav_url");
      input.readOnly = false;
      input.focus();
      input.select();
    });

    $("connect-form").addEventListener("submit", async (e) => {
      e.preventDefault();
      const webdavUrl = ($("webdav_url").value || "").trim();
      if (!/^https?:\\/\\//i.test(webdavUrl)) {
        alert("WebDAV URL must start with https:// (got: " + webdavUrl + ").");
        $("webdav_url").focus();
        return;
      }
      if (!webdavUrl.toLowerCase().includes("/webdav")) {
        alert("WebDAV URL should contain /webdav/ — current value: " + webdavUrl);
        $("webdav_url").focus();
        return;
      }
      try {
        await api("/api/connect", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            webdav_url: webdavUrl,
            username: $("username").value,
            password: $("password").value,
            remote_file: $("remote_file").value,
            transfer_code: $("transfer_code").value,
          }),
        });
        $("webdav_url").readOnly = true;
        await refresh(true);
      } catch (err) {
        alert(err.message || String(err));
        await refresh(false);
      }
    });

    $("refresh").addEventListener("click", async () => {
      await api("/api/refresh", { method: "POST" });
      await refresh(false);
    });

    $("disconnect").addEventListener("click", async () => {
      await api("/api/disconnect", { method: "POST" });
      $("password").value = "";
      $("transfer_code").value = "";
      await refresh(true);
    });

    document.querySelectorAll("button.tab").forEach((b) => {
      b.addEventListener("click", () => setTab(b.dataset.tab));
    });

    refresh(true);
  </script>
</body>
</html>
"""


UNAUTHORIZED_HTML = """<!DOCTYPE html>
<html lang="en"><body style="font-family:sans-serif;background:#12160f;color:#e7efe3;padding:2rem">
<h1>aNote web</h1>
<p>This companion is listening beyond localhost and needs its session token.</p>
<p>Open the <code>?token=…</code> URL printed when the server started.</p>
</body></html>
"""


class Handler(BaseHTTPRequestHandler):
    server_version = "anote-web/1.1"

    def log_message(self, fmt: str, *args: Any) -> None:
        text = fmt % args
        redacted = []
        rest = text
        while "token=" in rest:
            head, _, tail = rest.partition("token=")
            redacted.append(head + "token=")
            end = 0
            while end < len(tail) and tail[end] not in "& \"'":
                end += 1
            redacted.append("***")
            rest = tail[end:]
        redacted.append(rest)
        print(f"[anote-web] {self.address_string()} - {''.join(redacted)}")

    def _route(self) -> tuple[str, dict[str, list[str]]]:
        parsed = urlparse(self.path)
        return parsed.path, parse_qs(parsed.query)

    def _admit(self, path: str, query: dict[str, list[str]]) -> bool:
        if not STATE.auth_required:
            return True
        query_token = (query.get("token") or [""])[0]
        if path in ("/", "/index.html") and tokens_match(query_token, STATE.session_token):
            self.send_response(302)
            self.send_header("Location", "/")
            self.send_header(
                "Set-Cookie",
                f"{SESSION_COOKIE}={STATE.session_token}; HttpOnly; SameSite=Strict; Path=/",
            )
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            return False
        header = self.headers.get("X-Anote-Token") or ""
        cookie = cookie_value(self.headers.get("Cookie"), SESSION_COOKIE)
        if tokens_match(header, STATE.session_token) or tokens_match(cookie, STATE.session_token):
            return True
        if path.startswith("/api/"):
            self._json(401, {"error": "Session token required"})
        else:
            self._send(401, UNAUTHORIZED_HTML.encode("utf-8"), "text/html; charset=utf-8")
        return False

    def _send(self, code: int, body: bytes, content_type: str) -> None:
        self.send_response(code)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _json(self, code: int, obj: Any) -> None:
        data = json.dumps(obj).encode("utf-8")
        self._send(code, data, "application/json; charset=utf-8")

    def _read_json(self) -> dict[str, Any]:
        length = int(self.headers.get("Content-Length") or "0")
        if length > 2_000_000:
            if length:
                self.rfile.read(length)
            return {"_too_large": True}
        raw = self.rfile.read(length) if length else b"{}"
        try:
            obj = json.loads(raw.decode("utf-8"))
        except Exception:  # noqa: BLE001
            return {}
        return obj if isinstance(obj, dict) else {}

    def do_GET(self) -> None:  # noqa: N802
        path, query = self._route()
        if path in ("/favicon.svg", "/favicon.ico"):
            # Square split into two horizontal bands: green (top) and yellow (bottom).
            svg = (
                '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">'
                '<rect width="32" height="16" fill="#7cb87a"/>'
                '<rect y="16" width="32" height="16" fill="#e6c84a"/>'
                "</svg>"
            )
            self._send(200, svg.encode("utf-8"), "image/svg+xml")
            return
        if not self._admit(path, query):
            return
        if path in ("/", "/index.html"):
            token_js = json.dumps(STATE.session_token if STATE.auth_required else "")
            page = INDEX_HTML.replace("%%ANOTE_TOKEN_JS%%", token_js)
            self._send(200, page.encode("utf-8"), "text/html; charset=utf-8")
            return
        if path == "/api/status":
            self._json(200, STATE.snapshot())
            return
        self._json(404, {"error": "not found"})

    def do_POST(self) -> None:  # noqa: N802
        path, query = self._route()
        if not self._admit(path, query):
            return
        try:
            length = int(self.headers.get("Content-Length") or "0")
        except ValueError:
            length = 0
        if length > 2_000_000:
            self.rfile.read(length)
            self._json(413, {"error": "Request is too large"})
            return
        if path == "/api/note":
            self._save_edit("notes")
            return
        if path == "/api/clipboard":
            self._save_edit("clipboard")
            return
        if path == "/api/connect":
            body = self._read_json()
            webdav_url = (body.get("webdav_url") or "").strip() or STATE.webdav_url
            remote_file = (body.get("remote_file") or "").strip() or STATE.remote_file or DEFAULT_REMOTE_FILE
            username = (body.get("username") or "").strip() or STATE.username
            _, url_err = join_webdav(webdav_url, remote_file)
            if url_err:
                with STATE.lock:
                    STATE.last_error = url_err
                self._json(400, {"error": url_err, **STATE.snapshot()})
                return

            with STATE.lock:
                STATE.webdav_url = webdav_url
                STATE.username = username
                password = body.get("password")
                if isinstance(password, str) and password.strip() != "":
                    STATE.password = password.strip()
                code = body.get("transfer_code")
                if isinstance(code, str) and code.strip() != "":
                    STATE.transfer_code = code.strip().replace(" ", "").replace("-", "")
                STATE.remote_file = remote_file
                has_password = bool(STATE.password)
                has_code = bool(STATE.transfer_code)
                has_user = bool(STATE.username)
                STATE.connected = has_password and has_code and has_user
                if not has_user:
                    STATE.last_error = "WebDAV username required"
                elif not has_password:
                    STATE.last_error = "WebDAV password required (share password, not the transfer code)"
                elif not has_code:
                    STATE.last_error = "Transfer code required (from aNote → show transfer code)"
                else:
                    STATE.last_error = None
            if not STATE.connected:
                self._json(400, {"error": STATE.snapshot()["last_error"], **STATE.snapshot()})
                return
            err = refresh_now()
            if err:
                self._json(400, {"error": err, **STATE.snapshot()})
                return
            try:
                save_local_config(STATE)
            except Exception as exc:  # noqa: BLE001
                with STATE.lock:
                    STATE.last_error = f"Loaded OK, but could not save local.json: {exc}"
            self._json(200, STATE.snapshot())
            return

        if path == "/api/refresh":
            err = refresh_now()
            if err:
                self._json(400, {"error": err, **STATE.snapshot()})
                return
            self._json(200, STATE.snapshot())
            return

        if path == "/api/disconnect":
            with STATE.lock:
                STATE.connected = False
                STATE.password = ""
                STATE.transfer_code = ""
                STATE.notes = []
                STATE.clipboard = []
                STATE.contacts = []
                STATE.bookmarks = []
                STATE.cipher = b""
                STATE.etag = None
                STATE.last_error = None
                STATE.repository_id = None
                STATE.revision = None
            self._json(200, STATE.snapshot())
            return

        if path == "/api/copy":
            body = self._read_json()
            text = body.get("text") if isinstance(body.get("text"), str) else ""
            err = copy_to_linux_clipboard(text)
            if err:
                self._json(500, {"error": err})
                return
            self._json(200, {"ok": True})
            return

        self._json(404, {"error": "not found"})

    def _save_edit(self, kind: str) -> None:
        body = self._read_json()
        if body.get("_too_large"):
            self._json(413, {"error": "Request is too large"})
            return
        if kind == "notes":
            html = body.get("html") if isinstance(body.get("html"), str) else ""
            item: dict[str, Any] = {"html": html}
            if isinstance(body.get("id"), str) and body.get("id"):
                item["id"] = body["id"]
            edit: dict[str, Any] = {"notes": [item]}
        else:
            item = {}
            if isinstance(body.get("id"), str) and body.get("id"):
                item["id"] = body["id"]
            if body.get("deleted") is True:
                item["deleted"] = True
            elif isinstance(body.get("text"), str):
                item["text"] = body["text"]
            edit = {"clipboard": [item]}
        err = save_edit(edit)
        if err:
            code = 409 if "another device" in err or "deleted on another" in err else 400
            self._json(code, {"error": err, **STATE.snapshot()})
            return
        self._json(200, STATE.snapshot())


def main() -> None:
    host = os.environ.get("ANOTE_WEB_HOST", DEFAULT_HOST)
    port = int(os.environ.get("ANOTE_WEB_PORT", str(DEFAULT_PORT)))
    env_token = (os.environ.get("ANOTE_WEB_TOKEN") or "").strip()
    if host_requires_token(host) or env_token:
        token = env_token or STATE.session_token or secrets.token_urlsafe(32)
        STATE.session_token = token
        STATE.auth_required = True
        try:
            save_local_config(STATE)
        except Exception as exc:  # noqa: BLE001
            print(f"[anote-web] could not store the session token: {exc}")
        print(f"session token required — open http://{host}:{port}/?token={token}")
    build_err = ensure_decrypt_built()
    if build_err:
        print(f"[anote-web] warning: {build_err}")
    httpd = ThreadingHTTPServer((host, port), Handler)
    print(f"anote-web listening on http://{host}:{port}/")
    if STATE.webdav_url or STATE.username:
        print(f"loaded local.json for user={STATE.username!r} url={STATE.webdav_url!r}")
    else:
        print("no local.json yet — enter WebDAV settings in the browser (saved to gitignored local.json)")
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        print("\nanote-web stopped")


if __name__ == "__main__":
    main()
