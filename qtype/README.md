# qtype (.NET 11 for Windows)

Lightweight framework-dependent single-file Windows typing assistant (`qtype.exe`, ~340 KB) bundling four UI display modes, a built-in **Settings & Live Playground** window, per-app exclusions, and persisted settings, backed by the shared `engine/` EN+CS tables (`475k` words, bigrams, trigrams, SymSpell typo repair, 2-word split repair, and both 6-layer `StripedLM` neural models).

Requires the `.NET 11` Windows Desktop Runtime (`x64`).

## Included Display Modes (Switch Live via Settings, Tray, or `Ctrl+Shift+M`)

1. **Caret Pill:** Horizontal 5-chip translucent capsule gliding under your text cursor (amber on typos, cyan on Czech diacritics).
2. **Bottom Dock:** Fixed `4x2` (8-chip) translucent glass bar above the taskbar (draggable by its top bar, pin-to-top and ghost-idle options).
3. **Quiet Whisper:** Invisible during clean typing; surfaces a compact color-coded card near the caret only for typos, missing Czech diacritics, or high-saving long completions.
4. **Popup List:** Compact vertical card at the caret (5 rows, flipping bottom-to-top with the footer moved out of the way when above the cursor) with bold suffix diff, cyan diacritic highlighting, and `Alt+Up`/`Alt+Down` selection.

## Controls & UX Features

- **Settings & Typo Lab (`Ctrl+Shift+O` or left-click the tray icon):** Visual mode picker, built-in live typing test box (with a 1-click Signal bilingual typo sample), theme & transparency controls, **Typo & Spellcheck Prototypes (1-4)** toggles, editable personal words & `typo=Fix` rules, and an editable **Paused Apps** list (pre-populated with common terminals and IDEs such as `WindowsTerminal`, `powershell`, `Code`, `devenv`, and `rider64` so `Tab` stays owned by your IDE/shell).
- **Dedicated Keyboard Shortcuts window (`Shortcuts...` in Settings or Tray -> `Keyboard shortcuts...`):** Rebind or disable (`None`) every global and inline/contextual shortcut live with hook-level press-to-record capture, including **`F13`-`F24`** as both standalone keys and held modifiers (plus a 1-click **Primary Modifier Swap** between `Alt` and `F13`-`F24` across all Alt-family shortcuts), double-Esc timing/duration controls, scope-aware conflict warnings, and **Export / Import** to portable `.json` files (`qtype-shortcuts.json`) for moving your bindings to another device.
- `Tab`: Accept the highlighted suggestion (`Tab` and `Alt+2`..`Alt+8` badges are shown explicitly on chips).
- `Alt+1` to `Alt+8`: Accept suggestion 1 to 8 (`Ctrl` excluded so Czech `AltGr` stays intact).
- `Alt+M`: Toggle the quick emoji strip (`😁 🤣 🥹 ❤️ 😭 😋 🫠 😅` by default, editable in Settings) right in your active overlay; insert with `Tab`, `Alt+1..8`, or click, and keep holding `Alt` while tapping `1..8` repeatedly to insert multiple emojis before releasing `Alt`.
- `Alt+Up` / `Alt+Down`: Move selection in Popup List mode (automatically matches visual direction when flipped above the cursor).
- **Typo & Spellcheck Prototypes (toggle individually or together in Settings or Tray -> Typo Prototypes):**
  1. **Post-Space Lookback Whisper (`Alt+Backspace` fix, `Alt+L` keep):** Catches 1-edit and 2-edit finished-word typos (`insiporovat -> inspirovat`) after `Space` or punctuation, keeping a compact badge above the caret line for the next ~45 characters so `Alt+Backspace` fixes it retroactively without breaking stride and `Alt+L` saves intentional new words to `personal-overrides.json`.
  2. **Two-Tier Space Auto-Fix (`Backspace` instant undo):** Auto-replaces only near-certain 1-edit OOV typos (`chatgpd -> ChatGPT`) and personal `typo=Fix` / `decisions.tsv` `REPLACE:` rules on `Space`, handing 2-edit or uncertain words to Lookback Whisper instead of guessing.
  3. **Whole-Draft Scanner (`Ctrl+Shift+K` / idle pause) & Chat `Enter` Send Guard:** Scans every word in your draft (recognizing productive Czech loanword case endings like `Signalu`, `Discordu`, `Clauda`, `enginu` and prefixes like `vyexportoval`); optional Send Guard intercepts `Enter` in chat apps (`Signal`, `Discord`, `Slack`, `Teams`, `Telegram`, `WhatsApp`, plus the Settings Test Box) when unreviewed typos remain (`Tab` fixes all, `Enter` again sends as-is).
  4. **Peripheral Caret Pulse & Soft Headphone Tick:** Click-through 440 ms amber caret glow and/or synthesized 24 ms tactile headphone micro-click when spacing past an unknown word.
- **Smart auto-space snap-back (ON by default):** Accepting a suggestion inserts a trailing space. Typing `, . ; ! ?` moves the punctuation before the space (`"first "` + `,` -> `"first, "`), keeps chaining `Tab` spaced cleanly (`"first, second "`), snaps repeated punctuation (`...`, `?!`), and swallows a reflexive `Space` so you never get double spaces.
- `Esc`: Dismiss the current popup.
- `Esc, Esc` (quick double `Esc`) or clicking **`×`** on any popup: Temporarily snooze `qtype` in the current app for 30 minutes (or until that app closes).
- `Alt+Space`: Summon / wake the overlay right at your cursor (un-snoozes the current app if snoozed, syncs text before the caret, and swallows the Windows titlebar system menu).
- `Alt+Q`: Reset typing context (empties the inner buffer, clears pending lookback/draft state, and starts fresh from your next keystroke; strictly excludes `Ctrl` so Czech `AltGr+Q` `\` stays intact).
- `Ctrl+Shift+M`: Cycle through the four display modes live.
- `Ctrl+Shift+Space`: Pause or resume globally.
- **Tray icon (left-click for Settings, right-click for quick menu):** Includes 1-click **"Snooze in `<last active app>`"** and **"Pause permanently in `<last active app>`"** toggles. Settings and customizable `"Shortcuts"` persist in `%LocalAppData%\qtype\settings.json`.

## Shared Data & Optional Personal Models

- **Stock engine data (`dist/data/`):** Populated by `build.sh` from `../engine/data/` (~16 MB total).
- **Personal models:** Drop `personal-model.json`, `lm-en.personal.bin`, `lm-cs.personal.bin`, or `decisions.tsv` into `dist/data/` (or `dist/` next to `qtype.exe`, or `%LocalAppData%\qtype\`). Live `Alt+L` learned words and custom `typo=Fix` rules persist in `%LocalAppData%\qtype\personal-overrides.json`.

## Building

```bash
bash qtype/build.sh
```
