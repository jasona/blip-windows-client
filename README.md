# Blip for Windows

iMessage on Windows, through the Blip bridge on your Mac.

This is a native Windows client (.NET 10, Avalonia with the Fluent theme) for the Mac-side bridge
from [Blip](https://github.com/nixfred/blip). It reads your conversations, sends texts and
files, shows attachments, tapbacks, replies and read receipts, and updates in about two
seconds when a message lands. As with Blip on Linux, the Mac does the iMessage work and
Windows is a thin client. There's no server on the Mac, and nothing changes on the Mac beyond
enrolling one more ssh key. The only message text kept on Windows is an optional
encrypted startup snapshot (see [Startup cache](#startup-cache)).

It lives outside the Blip repository on purpose. The bridge stays upstream, and this client
pins the bridge contract it was tested against (see [Compatibility](#compatibility)).

## How it works

```
 Windows (this app)                                   Mac (Blip bridge, unchanged)
 ┌───────────────────────────┐   one SSH connection   ┌──────────────────────────────────┐
 │ Blip.Windows (Avalonia)   │   many channels        │ authorized_keys:                 │
 │  └ Blip.Core              │ ─────────────────────▶ │  restrict,command="…/blip-       │
 │     ├ SshBridgeTransport  │  imsg serve  ×2 (pool) │  dispatch" <this key>            │
 │     │  (SSH.NET, pinned   │  imsg watch  (push)    │      │                           │
 │     │   host key)         │  one-shot: imsg-send,  │      ▼                           │
 │     ├ BlipClient          │  imsg-read, attachment │ imsg / imsg-send / imsg-read …   │
 │     └ BridgeMonitor       │                        │ chat.db (read-only) + Messages   │
 └───────────────────────────┘                        └──────────────────────────────────┘
```

- **Transport.** One persistent SSH.NET connection with several channels on it. Windows
  OpenSSH has no ControlMaster, so calling `ssh.exe` for each request would pay a full
  handshake every time.
- **Reads** go over two pooled `imsg serve` channels, which keep one chat.db handle open per
  channel. A query costs the SQL, not ~90 ms of ssh and Python startup. If a channel dies,
  the call falls back to a one-shot run.
- **Push.** `imsg watch` prints a timestamp whenever chat.db changes. That's an
  invalidation, never message content. A heartbeat every 30 s means silence longer than 75 s
  counts as a dead link, and the client reconnects with backoff.
- **Sends** use `imsg-send --yes --text-stdin`. Message text, captions, search queries and
  reply bodies always travel on stdin, never in argv, as on Linux.

## Setup

### On the Mac (once)

If you already use Blip from Linux, this is done: the tools are in `~/.blip/bin` and the
Full Disk Access and Automation grants are in place. Skip to Windows.

Otherwise, from a checkout of Blip on the Mac:

```sh
bridge/mac/install.sh      # copies the tools to ~/.blip/bin, turns on Remote Login, checks TCC
```

Then grant the two permissions that can't be scripted, as Blip's README describes. Full Disk
Access goes to `/usr/libexec/sshd-keygen-wrapper`, and the Automation prompt to let it control
Messages appears on the Mac's screen. `python3 ~/.blip/bin/blip-check` tells you what's
still missing.

### On Windows

1. Build and run (see below). On first launch the settings window opens.
2. **Your Mac.** Enter `user@your-mac`, the same target you'd use with ssh.
3. **Key.** Click *Create key*. This runs Windows' own `ssh-keygen` to make a dedicated
   ed25519 key at `%USERPROFILE%\.ssh\blip_ed25519`. Don't use your everyday key.
4. **Enroll.** Click *Copy command* and paste it into Terminal on the Mac. It appends one
   line to `~/.ssh/authorized_keys`:
   `restrict,command="$HOME/.blip/bin/blip-dispatch" ssh-ed25519 AAAA… blip-windows@PC`.
   That key can run the eight bridge tools and nothing else, with no shell and no forwarding.
5. **Test connection.** The first connection shows the Mac's host key fingerprint. Compare
   it with `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` on the Mac and accept. From then
   on the key is pinned, and a changed key is refused, never silently re-trusted.
6. Save.

Settings live in `%APPDATA%\Blip\bridge.conf`. It uses the same `key=value` format and keys
as the Linux `bridge.conf`, plus `port`, `host_key`, `push_read` and `local_cache`.

### Message filters

Use the **Messages** picker above the sidebar search to switch folders. Search and pins follow the selected folder. **Messages** shows direct conversations matched to a contact on your Mac and groups with at least one recognized participant. A direct conversation is still known when multiple saved cards share its number or email. If the cards agree on the first name and one surname expands the other’s initial, Blip uses the fuller name. Otherwise, conflicting names leave the number or email visible. The Mac’s Unknown Senders and Spam flags also keep a conversation out of Messages. **Unknown Senders** includes unrecognized conversations and those the Mac flagged as unknown. **Spam** follows the Mac’s spam flag. These filters use the bridge’s sidebar window (the newest 300 chats plus unread conversations on supported bridge versions).

**Transactions** and **Promotions** use English-language rules on the latest incoming SMS, MMS, or RCS preview from a filtered or unidentified sender. For example, an order confirmation matches Transactions and a coupon matches Promotions. These are Blip classifications and can differ from your iPhone’s filtering extension. Spam is excluded from both.

### Startup cache

The bridge has no incremental feed (`imsg watch` only says *something* changed), so the
client makes startup fast locally instead:

- **Sidebar and recent threads.** With `local_cache=on`, Blip opens from an encrypted snapshot while it refreshes from the Mac. Windows uses DPAPI. On Linux the snapshot is under the account's local application data directory, normally `~/.local/share/Blip/snapshot.bin`. Its AES-GCM key lives in the desktop keyring via `secret-tool`. If the keyring is unavailable, live loading still works. Turning off the cache deletes the snapshot.
- **Conversation history.** Blip preloads the five most recently active conversations in each filter as its list becomes ready. It reads one thread at a time and shares cached history when a conversation appears in several filters. Spam thread history stays in memory. Preloading preserves unread status. Opening a thread displays the newest 32 messages. **Load earlier messages** reveals more, fetching additional history as needed. Blip keeps up to 80 messages from each of up to 25 opened or preloaded threads. Reopening a current thread uses memory immediately. A change reported by the Mac invalidates its freshness so edits, receipts and reactions can refresh too.
- **Filter lists.** Once Messages and the open thread are ready, Blip fetches the other four sidebar lists in the background. Opening a filter during that fetch uses the request already in progress. Subsequent updates refresh the selected filter and keep the others available from memory. With the startup cache enabled, these lists and their sidebar previews can appear immediately on the next launch while Blip checks for changes.
- **Photos and attachments.** Blip loads contact and group photos as sidebar rows appear and caches those photos and missing-photo results on disk for a day. For each recent thread in every filter, Blip preloads up to four of the newest image previews from the 32 messages initially shown. One background thumbnail transfer runs at a time. Blip saves the JPEG previews in its 500 MiB attachment cache (normally `~/.local/share/Blip/att` on Linux) and reuses them after a restart. The cache evicts the least recently used files when it fills. Blip keeps up to 64 MiB of decoded previews in memory for quick display. Other previews load as you scroll.
- **Photo viewer.** Opening a thread preloads and decodes the 2560-pixel viewer copies of its two newest photos among the 32 newest messages. A click shares any download in progress. Switching threads drops queued photos from the previous thread and lets its active download finish. Larger copies share the attachment disk cache across restarts. As you scroll, photos that come into view also queue their viewer copies. Opening a photo preloads the next and previous photos in viewer order. Each step moves that preload window, and closing the viewer drops queued neighbor requests.

Deleting any of these files is always safe: everything comes back from the Mac.

## Build, test, run

Requires the .NET 10 SDK.

```powershell
dotnet build                     # whole solution (also builds on Linux/macOS for CI)
dotnet test tests/Blip.Core.Tests
dotnet test tests/Blip.Ui.Tests  # headless Avalonia + Skia, writes screenshots to $BLIP_UI_SHOTS
dotnet run --project src/Blip.Windows
# a single self-contained exe:
dotnet publish src/Blip.Windows -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

### End-to-end tests

`tests/Blip.Core.E2E` runs over real SSH against a **stub Mac**: a local `sshd` on Linux
whose `authorized_keys` pins a fresh key to the real `blip-dispatch`, which runs the real
`imsg` against a synthetic chat.db with invented people and 555-01xx numbers. Only
`imsg-send` and `imsg-read` are stubbed, because AppleScript can't run off a Mac. The stubs
record argv and stdin, so the tests prove message text crossed byte for byte on stdin.

```sh
sudo tests/e2e/setup-stub-mac.sh /path/to/blip
eval "$(sudo tests/e2e/setup-stub-mac.sh --env)"
dotnet test tests/Blip.Core.E2E
```

Never point the E2E tests at a real Mac, because the send tests would send real messages.
They skip themselves unless the stub's environment variables are set. With the same
environment, `tests/Blip.Ui.Tests` also drives the real main and settings windows against the
stub Mac and saves a screenshot of each screen.

### Picking emoji and reacting

Click the smiley in the composer or press **Ctrl+Shift+E** while typing. Search by English name, keyword, or emoji. Click a result or press **Enter** to insert the first match at the caret or replace selected text. Both pickers show your 21 most recently inserted emoji and added reactions first, newest first. Blip saves this list locally across restarts. The picker works offline and uses the bundled Unicode Emoji 17.0 catalog.

Tapbacks are on by default. Right-click a message and choose **React with emoji**. The six classic Tapbacks use the classic bridge commands. **Choose emoji…** opens the searchable picker on Macs whose `imsg-react` supports `--emoji-stdin`. Choosing your current reaction again removes it. The Mac needs Accessibility permission for Tapbacks.

### Why Avalonia, and how emoji work

WPF draws colour fonts in monochrome, so emoji came out black and white. Avalonia renders
through Skia, which draws Segoe UI Emoji (COLR) and Noto Color Emoji (CBDT) in colour,
including in text boxes. Two details make that hold everywhere:

- Font fallback takes the first font that has a glyph. Inter, like most text fonts, carries
  monochrome ❤ ‼ ▶ ☀ ⚠ and a few others, so the UI font is **Blip Inter**
  (`Assets/Fonts`, built by `tools/make_text_font.py`, SIL OFL), Inter without those
  codepoints. Anything it lacks falls back to the colour emoji font. The same font is used on
  every OS, so the app looks the same in CI screenshots and on Windows.
- Avalonia keeps the fallback font running across the following whitespace, and emoji fonts
  have an emoji-wide space. `EmojiTextPresenter` (used by every TextBox via the template in
  `App.axaml`) ends the fallback run at that space, and `EmojiText` does the same split for
  read-only text.

## What works

| | |
|---|---|
| Conversation list | Every conversation, Messages' pins first in Messages' order, unread dots from the Mac's own read state (shared with your iPhone and the Linux client), contact and group photos, re-keyed groups folded into one |
| Thread | Text with colour emoji (selectable, and in colour while typing too), inline image previews (HEIC converted on the Mac), file chips, tapbacks, inline-reply quotes, edited and unsent markers, send effects, link titles, "Read 4:42 PM" / "Delivered", failed-delivery flags. Your bubbles are green only for RCS; iMessage and SMS draw blue (display only: SMS threads still send as SMS) |
| Send | Text (Enter; Shift+Enter for a newline), files by button, drag and drop or Ctrl+V (images and copied files), caption with the last file, SMS/RCS chosen by the same rules as Linux (`SendServiceSelector`), groups by their AppleScript GUID, new conversation to a number or email |
| Live | Push within ~2 s, toasts for new messages (one per conversation, click to open; muted conversations stay quiet), tray icon with unread count, close-to-tray |
| Reactions, replies and reads | Tapbacks, threaded replies, and **Sync reads and send read receipts** are on by default. You can turn each off in Settings. Right-click a message and choose **Reply** to send a threaded text reply through a Mac bridge that provides `imsg-reply`. Read syncing (`push_read`) marks a conversation read when its newest messages are visible in the active Blip window. This can bring Messages forward on the Mac. Background preloads and the Spam folder preserve unread status. Apple Messages controls outgoing iMessage receipts through its global and per-conversation **Send Read Receipts** settings. |
| Look | Messages' bubbles (runs grouped per sender, tails, tapbacks on the corner, time on hover) on a Windows 11 window: Mica backdrop where available, title bar built into the sidebar and header, light and dark from the system. Ctrl+N new message, Ctrl+F search |
| Startup | Opens from an encrypted snapshot, cached photos and recently opened threads, then refreshes live ([Startup cache](#startup-cache)) |
| Safety | Host key pinning, a confined key, text on stdin only, message text on disk only in the encrypted snapshot (and only with `local_cache`), Mark-of-the-Web on every downloaded attachment, and program files (`.exe`, `.lnk`, `.js`, …) shown in Explorer but never launched |

### Not yet

- Spell check in the message box. WPF used the Windows spell checker; Avalonia has none
  built in.
- Message search UI. `BlipClient.SearchAsync` exists, but there's no screen for it yet.
- Playing voice messages. iPhone audio is CAF, which Windows can't play by default; Linux
  re-encodes it with ffmpeg. For now it opens in your default app.
- Sticker overlays, contact cards, Shared City, the security-code
  autofill.
- The self-thread duplicate fold (`dedupeSelfEcho` in collector.ts).

## Compatibility

Tested against Blip `63f42e1` (bridge `claude-on-mac 3f93270`, v2.0.0 + Blip extensions; see
`bridge/BRIDGE-VERSION` in Blip). The wire contract is the bridge's argv plus its JSON. The
fixtures in `tests/Blip.Core.Tests/Fixtures` are real `imsg` output, and the E2E suite runs
the real tools, so rerun both after updating the Mac side.

## Layout

```
src/Blip.Core        transport, wire models, client API, push monitor, attachment cache (net10.0, cross-platform)
src/Blip.Windows     the Avalonia app (Windows: toasts, DPAPI, tray; builds and runs headless on Linux)
tests/Blip.Core.Tests   unit + contract tests (no network)
tests/Blip.Core.E2E     real SSH against a stub Mac
tests/Blip.Ui.Tests     headless UI tests and screenshots, against the stub Mac
tools                   font build script
tests/e2e               stub-Mac setup script, synthetic chat.db, send stub
```
