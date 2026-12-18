# aNote web

Desktop companion for Notes, Clip, Bookmarks, and Contacts from the encrypted aNote/SilentNotes WebDAV repository.

## What it does

1. Downloads `silentnotes_repository.silentnotes` from WebDAV
2. Decrypts with your **transfer code** (SilentNotes `Cryptor`)
3. Shows Notes, Clip, Bookmarks (with note backlinks), and Contacts
4. Saves note and clipboard edits by merging them with a fresh download through `NoteRepositoryMerger`, then PUT

Safe-locked notes stay locked. A save that would overwrite a newer copy of the same note or clip is rejected until you refresh.

## Local settings (not published)

Copy the example and fill in your values:

```bash
cp tools/anote-web/local.example.json tools/anote-web/local.json
```

`local.json` is gitignored. The UI also writes it after a successful Connect (WebDAV URL, username, password, transfer code).

## Run

```bash
./tools/anote-web/run.sh
```

Open `http://127.0.0.1:8787/`.

Enter WebDAV URL / username / password and the aNote transfer code, then **Connect & load**. Use **Refresh** to pull again. **Save** on a note or clip merges with the server before upload.

The server binds to localhost. To reach it from another machine on the LAN:

```bash
ANOTE_WEB_HOST=0.0.0.0 ./tools/anote-web/run.sh
```

That prints a session token and the URL `http://0.0.0.0:8787/?token=…`. The token is remembered in gitignored `local.json`. Set `ANOTE_WEB_TOKEN` to choose it yourself. Requests without the token are rejected.

Env:

- `ANOTE_WEB_HOST` (default `127.0.0.1`)
- `ANOTE_WEB_PORT` (default `8787`)
- `ANOTE_WEB_TOKEN` (optional; required automatically when the host is not loopback)
