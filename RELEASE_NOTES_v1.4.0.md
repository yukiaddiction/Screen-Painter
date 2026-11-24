# Screen Painter v1.4.0 — Multi-Stack Redesign

**App version:** 1.4.0 · **Build:** 15

## 🎨 New design

The whole app was rebuilt around three independent navigation stacks under one tab bar. Each tab
keeps its own history, so switching tabs no longer loses where you were.

- **Browse** — an always-dark canvas of bento cards. Each collection is a collage tile with its name
  and target screen, and nothing else. Tapping a tile opens its pictures.
- **Rotate** — a flat, dense list of what runs and when: target and trigger pills, an enable switch,
  and an overflow menu for *Apply now*, *Open pictures* and *Delete*.
- **Settings** — accounts, background stability, logs, auto-framing and updates, on flat Material
  sections instead of shadowed cards.

The tab bar is painted from the app's own dark palette in both themes, because it sits directly
under the always-dark Browse canvas.

## 🖼️ Full-screen preview (new)

Tapping a picture now opens a preview instead of jumping straight into the framing editor.

- **Live lock-screen clock** — the current time and date are drawn over the wallpaper exactly where
  the lock screen puts them, updated every second.
- **Gestural swipe** — swipe left/right for the next or previous picture in the collection.
- **Tap to hide the chrome** — one tap removes the top bar, clock and dock for an unobstructed view.
- **Floating glass dock** — apply this picture, open it in the framing editor, or close. MAUI has no
  backdrop blur, so the glass is composed from a smoked translucent fill, a hairline light stroke
  and a soft shadow.

The *apply* action only appears for local folders: a cloud identifier is a remote id, and applying
a cached preview instead would silently set a downscaled copy.

## 📐 Flat 2.0 / Material controls

Collection configuration was rebuilt with outlined fields, flat bordered sections and a weekday
**filter-chip row** replacing the old 20 dp checkboxes — seven 40 dp targets instead of tiny ones.
Every existing binding, command and setting is unchanged.

## 🍃 Compatibility

- No collection, account or framing data is affected; the storage format is untouched.
- Rotation behaviour, scheduling, framing, auto-framing and cloud providers are unchanged.
- Pictures still open in the framing editor — from the preview's dock or the Rotate tab.

## 🔍 Notes

- The tab bar carries text labels only. Shell tab icons take an image source and cannot render an
  emoji glyph reliably on every platform, so no icon is shown rather than a broken one.
- The preview shows the picture as a full-bleed fill; the exact applied crop stays in the framing
  editor, reachable from the dock.
