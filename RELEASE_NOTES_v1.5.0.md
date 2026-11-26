# Screen Painter v1.5.0 — Hardening Release

**App version:** 1.5.0 · **Build:** 16

This release is almost entirely internal. The screens, gestures and settings you already know are
unchanged; what changed is how carefully the app handles credentials, files, time and memory.

## One thing you will notice: local folder access

Android's All-Files-Access permission is gone. Local folders are now chosen through Android's own
system folder picker, and Screen Painter can only read the folders you pick there.

- **Existing collections** that still point at a plain storage path are not dropped. The collection
  editor shows a *Re-pick* button and asks once, with **Re-pick Now** / **Later**. Until you re-pick,
  the old path keeps working through the legacy route.
- **New folders** are picked with the system picker and remembered across restarts.

## Security

- WebDAV credentials are only ever sent to the server you configured; a redirect or a link pointing
  anywhere else is refused instead of being followed.
- OAuth sign-in tokens are confined to the account's own host, downloads are size-capped, and an
  expired token now says "re-authenticate" instead of looking like an empty gallery.
- Stored credentials use separate encryption and authentication keys, and a failed read no longer
  replaces the master key (which used to make saved passwords permanently unreadable).
- Passwords embedded in a WebDAV URL are moved into the encrypted fields, and URLs in logs have their
  credentials and signed query strings redacted.
- The background restart worker stops after repeated refusal instead of waking the device every five
  minutes forever, and tells you when it has given up.

## Reliability

- Auto-framing no longer fails on pictures that are almost exactly the screen's shape.
- Collection schedules respect the day the window starts, including overnight windows.
- Cloud downloads are written to a temporary file and renamed, so a dropped transfer can never leave
  a half picture in the cache.
- Rotation timestamps survive restarts, use UTC, and a failed apply releases its lock instead of
  freezing the collection for a whole interval.
- Photos taken in portrait are no longer displayed sideways (EXIF orientation is honoured for
  thumbnails, detection and the applied wallpaper).
- The face detector is serialised so two rotations can't drive the same native object at once.
- Screen on/off events are queued and coalesced rather than dropped, so the reveal/hide triggers no
  longer lose the last event.
- Deleting an account, removing a folder or clearing a per-image override now asks first; success
  messages only appear when the wallpaper was actually applied.

## Performance and polish

- Cached folder listings and streamed WebDAV responses; MediaStore queries are filtered instead of
  scanning every picture; thumbnails are evicted by real least-recently-used order.
- The log viewer pages through lines in a virtualised list instead of rendering the whole file.
- Applying a wallpaper holds fewer full-size bitmaps, and header reads happen off the UI thread.
- Text contrast now meets WCAG AA, every icon-only control is announced by screen readers, and touch
  targets are at least 48 dp.
- Applying a wallpaper or enabling a collection no longer reloads the list underneath itself, and
  returning to Browse keeps your scroll position.

## Under the hood

- The app now builds for Android only; the unused iOS, Mac Catalyst, Windows and Tizen targets are
  removed.
- Duplicated rules (schedule windows, credential handling, rotation loops, Android logging, image
  identity, JSON persistence) each have one implementation, and the test suite grew from 183 to 315
  tests.
- `appsettings.json` is embedded in the assembly, so the shipped tunables now actually load.

## Verification

Every change was compiled and unit-tested (`dotnet test` 315 passing, `dotnet build -f net9.0-android`
clean). Device-level checks still worth doing before shipping: the folder re-pick flow and SAF
enumeration, a WebDAV listing against your real server, and wallpaper apply on an Android 14 device
without the exact-alarm permission.
