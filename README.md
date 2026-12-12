# Caption Bridge

Reads Microsoft Teams live captions (English) through UI Automation, translates them to Vietnamese with Claude (`claude-haiku-5-5`), and shows them in an always-on-top overlay. No Teams Premium needed: Teams only has to show its normal live captions.

```
Teams caption pane ──UIA──▶ CaptionReader ──CaptionFinal──▶ TranslationQueue ──▶ ClaudeTranslator
                              │ (finalize/de-dup)               │ (1–3 lines + context)
                              └─CaptionPartial──▶ Overlay ◀─────┴─Translated──▶ Transcript (.txt/.srt)
```

> **Status:** everything is built and tested, but against a simulated caption window. The selectors that locate the
> real Teams caption pane (`selectors.json`) are a **draft** until they are checked against a dump from a real meeting
> (see [Finding the captions](#finding-the-captions-selectorsjson)).

## Install & run

1. Build once (needs the .NET 8 SDK: `winget install Microsoft.DotNet.SDK.8`):
   ```powershell
   .\publish.ps1
   ```
   This runs the unit tests and writes `publish\CaptionBridge.exe`, a self-contained single file that doesn't need .NET installed. Next to it are `appsettings.json`, `selectors.json`, `glossary.json` and `tools\TeamsUiaDump.exe`.
2. Run `publish\CaptionBridge.exe`. A **VI** icon appears in the tray, and an overlay near the bottom of the screen shows "Waiting for Teams…".
3. Right-click the tray icon → **Settings…** → paste your Anthropic API key → **Save**. The key is stored in Windows Credential Manager (`CaptionBridge/AnthropicApiKey`), never in a file. If no key is saved, the `ANTHROPIC_API_KEY` environment variable is used instead. With neither, captions are shown in English only.
4. Join a Teams meeting and turn on **Live captions** (More … → Language and speech → Show live captions). The overlay status changes to "Reading captions".

## Using the overlay

| | |
|---|---|
| Move / resize | Drag anywhere / drag the grip at the bottom-right corner |
| Click-through (mouse clicks pass through to Teams) | **Ctrl+Alt+T** (toggle), or tray → Click-through |
| Show / hide | **Ctrl+Alt+H**, or double-click the tray icon |
| Lines | Speaker + Vietnamese (large), original English (small, muted). A line still being spoken is shown in *italics* in English, then replaced when its translation arrives. A line that couldn't be translated stays in English, marked "(not translated)". |

Tray menu: Start/Stop reading, Show/Hide overlay, Click-through, Settings, Open transcripts / config / logs folder, Exit.

**Settings** (saved to `%APPDATA%\CaptionBridge\appsettings.json`): API key, model, translation on/off, font size, background opacity, number of lines, show original, hotkeys, finalize delay, transcript on/off and folder. There are also buttons to edit `selectors.json` and `glossary.json`.

## Files and folders

| What | Where |
|---|---|
| Shipped defaults | `appsettings.json`, `selectors.json`, `glossary.json` next to the exe |
| Your settings and edited copies (take precedence) | `%APPDATA%\CaptionBridge\` |
| Transcripts (`meeting-YYYY-MM-DD_HHmmss.txt` + `.srt`) | `%USERPROFILE%\Documents\TeamsCaptions` |
| Logs (rolling daily, 14 days) | `%LOCALAPPDATA%\CaptionBridge\logs` |

A new transcript starts with the first line after the app starts, or after 15 minutes without captions. A line that Teams later corrects replaces its earlier version in both files.

## Glossary (`glossary.json`)

```json
{
  "DoNotTranslate": [ "Contoso", "Azure DevOps", "Nguyễn Văn A" ],
  "Preferred": { "deadline": "hạn chót" }
}
```
Both lists go into the system prompt. Edit the file from Settings, then click **Save** to reload it.

## Finding the captions (`selectors.json`)

Teams draws captions in a WebView2 page. Caption Bridge finds them through the Windows UI Automation tree:

1. **Container:** a path of steps from the Teams window to the caption list. Each step searches inside the previous match.
2. **Items:** the caption lines inside the container.
3. **Speaker and text in each item:** by default, the speaker is the first text and the caption is the last text. Lines without a name inherit the previous speaker.

The default container rule looks for an element named "Captions" or "Live captions". **This is a guess.** To set it properly, run the discovery tool during a meeting with captions on:

```powershell
publish\tools\TeamsUiaDump.exe --list
publish\tools\TeamsUiaDump.exe --find "pineapple"            # say "pineapple" first
publish\tools\TeamsUiaDump.exe --watch --window 1 --filter "captions"
```

`--find` prints the chain of elements from the window down to the caption text. Copy what identifies the container into `selectors.json`: its Name, AutomationId, ClassName or ControlType. For example:

```json
"Container": [ { "Scope": "Descendants", "AutomationIdRegex": "closed-caption", "ControlType": "List" } ],
"Item":      { "Scope": "Children", "ControlType": "ListItem" },
"Speaker":   { "Scope": "Descendants", "ClassNameRegex": "author" },
"Text":      { "Scope": "Descendants", "ClassNameRegex": "caption-text" }
```

Selector fields: `Scope` (`Children` | `Descendants`), `ControlType`, `AutomationId`, `AutomationIdRegex`, `ClassNameRegex`, `NameRegex`, `RequireText`. Regexes are case-insensitive, and every field you set must match. Reload with Settings → Save.

The dumps contain what people said and their names. Use a test meeting, or delete anything sensitive before sharing a dump.

## How lines are finalized

Teams keeps rewriting the current line while someone talks. `LineStabilizer` emits:
- **Partial** each time a line changes (shown in italics);
- **Final** when the line hasn't changed for `FinalizeDelayMs` (default 800), **or** when a newer line appears below it (`NewerLineRule`: `AnyNewerLine` | `SameSpeakerOnly` | `Off`), **or** when it scrolls out of the pane or the pane disappears;
- a new **Final with the same line id** if Teams later revises a finished line. Changes to punctuation or casing only are ignored.

Duplicates are dropped by speaker + normalized text within `DedupWindowSeconds` (30 s). This covers Teams re-drawing the pane or the pane being popped out. If the meeting window closes, open lines are finalized and the reader keeps searching until a window with captions appears again.

## Translation

`ClaudeTranslator` (official Anthropic .NET SDK) sends 1–3 final lines per request, numbered, with the previous 4 lines as context. Settings used:
- thinking off and low effort, for low latency;
- the system prompt and glossary marked for prompt caching (Haiku only caches prompts above a minimum length, so with a short glossary this has no effect);
- an 8 s timeout, with up to 2 SDK retries using exponential backoff.

On any error, a refusal, or a reply that can't be split into lines, it shows the original English. A multi-line batch is first retried line by line. Lines that take longer than 1.5 s after finalizing are logged. `ITranslator` is the extension point for other providers.

## Development

```
src/CaptionBridge.Core       UIA snapshotting, CaptionReader, LineStabilizer, selectors, translator + queue,
                             transcript, config, Credential Manager (no UI)
src/CaptionBridge.App        WPF overlay, tray (WinForms NotifyIcon), settings, hotkeys, Serilog
src/TeamsUiaDump             Discovery console tool (Phase 0)
tests/CaptionBridge.Core.Tests  xUnit: finalize/de-dup, extraction, batching/fallback, prompt parsing, SRT
```

```powershell
dotnet test
dotnet run --project src/CaptionBridge.App
```

Performance notes:
- **Connected:** the reader polls only the caption container every 250 ms, using one cached UI Automation call.
- **Not connected:** it searches the Teams windows every 2 s.
- **Short timeouts:** UI Automation timeouts are shortened (1 s to connect, 3 s per call), so a closing meeting window can't stall the reader.

## TeamsUiaDump options

| Option | Meaning |
|---|---|
| `--list` / `--find "<text>"` / `--watch` | Mode. With none of these, the tool does a full dump to `.\dumps\`. |
| `--window <index or title>` | Use only this window. |
| `--filter <text>` | Watch: only show nodes whose text or ancestor chain contains this text. |
| `--root <path>` | Watch: start from a node path taken from a dump (for example `0/2/5`). |
| `--interval <ms>`, `--context <n>`, `--live`, `--text`, `--max-depth`, `--max-nodes`, `--max-text`, `--warmup`, `--out`, `--process` | See `--help`. |
