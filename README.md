# Caption Bridge

Reads Microsoft Teams live captions (English) through UI Automation, translates them to Vietnamese with Claude (`claude-haiku-5-5`), and shows them in an always-on-top overlay. No Teams Premium needed: Teams only has to show its normal live captions.

```
Teams caption pane ──UIA──▶ CaptionReader ──CaptionFinal──▶ TranslationQueue ──▶ ClaudeTranslator
                              │ (finalize/de-dup)               │ (1–3 lines + context)
                              └─CaptionPartial──▶ Overlay ◀─────┴─Translated──▶ Transcript (.txt)
```

> **Status:** everything is built and tested, but against a simulated caption window. The selectors that locate the
> real Teams caption pane (`selectors.json`) are a **draft** until they are checked against a dump from a real meeting
> (see [Finding the captions](#finding-the-captions-selectorsjson)).

## Install & run

1. Build once (needs the .NET 8 SDK: `winget install Microsoft.DotNet.SDK.8`):
   ```powershell
   .\tools\GetPiper.ps1   # optional, once: natural voice for Learn English (about 100 MB)
   .\publish.ps1
   ```
   This runs the unit tests and writes `publish\CaptionBridge.exe`, a self-contained single file that doesn't need .NET installed. Next to it are `appsettings.json`, `selectors.json`, `glossary.json` and `tools\TeamsUiaDump.exe`.
   `.\publish.ps1 -Zip` also packs that folder as `dist\CaptionBridge-<version>-portable-win-x64.zip`: unzip it anywhere and run `CaptionBridge.exe`.
2. Run `publish\CaptionBridge.exe`. The **Meetings** window opens and a speech-bubble icon appears in the tray. Click **💬 Live captions** in the Meetings window to show the caption overlay (near the bottom of the screen, "Waiting for Teams…"). Captions are read and saved whether the overlay is shown or not. Clicking the tray icon, or starting the exe again while it runs, brings the Meetings window back.
3. Right-click the tray icon → **Settings…** → paste your Anthropic API key → **Save**. The key is stored in Windows Credential Manager (`CaptionBridge/AnthropicApiKey`), never in a file. If no key is saved, the `ANTHROPIC_API_KEY` environment variable is used instead. With neither, captions are shown in English only.
4. Join a Teams meeting and turn on **Live captions** (More … → Language and speech → Show live captions). The overlay status changes to "Reading captions".

## Testing without a meeting (caption simulator)

Tray → **Test with simulated captions** (or start `CaptionBridge.exe --simulate`) opens a "Fake Teams meeting" window that behaves like the Teams caption pane:
- words appear one at a time, lowercase;
- a misheard word is corrected while the person is still speaking;
- punctuation and capitals are added when the sentence ends;
- consecutive lines from the same person show the name only once;
- old lines scroll out.

It loops over two short meetings. Caption Bridge reads it with the normal pipeline: overlay, Claude translation (if a key is set) and transcript. Click the menu item again, or close the window, to stop it.

You can also run it on its own: `powershell -ExecutionPolicy Bypass -File tools\FakeCaptions.ps1 [-WordMs 220] [-PauseMs 1500] [-Once]`. It is matched by the default container selector (an element named "Live Captions"). While the simulator is on, `powershell` is added to the process names that are searched.

## Using the overlay

| | |
|---|---|
| Move / resize | Drag anywhere / drag the grip at the bottom-right corner |
| Click-through (mouse clicks pass through to Teams) | **Ctrl+Alt+T** (toggle), or tray → Click-through |
| Show / hide | **Ctrl+Alt+H**, the **💬 Live captions** button in the Meetings window, or tray → Show/Hide overlay |
| Lines | Speaker + Vietnamese (large), original English (small, muted). A line still being spoken is shown in *italics* in English, then replaced when its translation arrives. A line that couldn't be translated stays in English, marked "(not translated)". |

Tray menu: Start/Stop reading, Show/Hide overlay, Click-through, Meeting type, Start new transcript, AI assistant, Meetings…, Settings, Open transcripts / config / logs folder, Exit.

**Settings** (saved to `%APPDATA%\CaptionBridge\appsettings.json`): API key, model, translation on/off, font size, background opacity, show original, hotkeys, finalize delay, transcript on/off and folder (with Browse…). There are also buttons to edit `selectors.json` and `glossary.json`.

## Light and dark mode

The Meetings, Add-word and Settings windows have a light and a dark theme. **Settings → Appearance → Theme**: Follow Windows (default), Light or Dark; the **🌙 / ☀** button at the top of the Meetings window switches at once. The choice is saved as `Theme` in appsettings.json. The caption overlay and the AI assistant panel are always dark. Colours are defined in `Theme.cs`, control styles in `Themes.xaml`.

## Files and folders

| What | Where |
|---|---|
| Shipped defaults | `appsettings.json`, `selectors.json`, `glossary.json` next to the exe |
| Your settings and edited copies (take precedence) | `%APPDATA%\CaptionBridge\` |
| Transcripts (one folder per meeting, see below) | `%USERPROFILE%\Documents\TeamsCaptions` (Settings → Folder) |
| Logs (rolling daily, 14 days) | `%LOCALAPPDATA%\CaptionBridge\logs` |

Transcripts are sorted by meeting type. Pick it from the tray (**Meeting type**: AI-Factory, AI-Daily, Meeting-Up, Chapterlead; the list is `Transcript.MeetingTypes` in appsettings.json). Each meeting gets a folder named by its start date and time, with two files:

```
TeamsCaptions\
  AI-Daily\
    2026-12-12 08-34\
      AI-Daily 2026-12-12 08-34 - full.txt   Vietnamese with the English under each line
      AI-Daily 2026-12-12 08-34 - en.txt     English only: give this one to Claude for meeting analysis
```

When a new meeting starts, the overlay shows a bar: "New meeting — save transcript to: [AI-Factory] [AI-Daily] [Meeting-Up] [Chapterlead]". Click one; if you don't, the last type is kept and the bar hides after 5 minutes. The overlay's bottom-left "Meeting: … ▾" button (and the tray) change the type at any time. If you pick the type after the meeting has started, its folder is moved to the new type. A new transcript starts with the first line after the app starts, after 15 minutes without captions, or after tray → **Start new transcript** (for back-to-back meetings). A line that Teams later corrects replaces its earlier version in both files. Set `Transcript.Srt` to `true` to also write a bilingual `.srt`.

## AI assistant (live summary + suggested questions)

Tray → **AI assistant**, or the **✨ AI** button at the bottom of the overlay, opens an always-on-top panel. While it is open, the meeting so far is sent to Claude and the panel shows, in Vietnamese:

- **Tóm tắt**: what the meeting is about and where it stands.
- **Câu hỏi gợi ý**: 3–5 questions that would help you understand the meeting better. Each has the English sentence (ready to ask), its Vietnamese meaning and why it helps. Click a question to copy the English.
- **Ý chính / Quyết định / Việc cần làm**: key points, decisions and action items.

The first analysis comes after about 3 lines; after that it refreshes when at least `Analysis.MinNewLines` (4) new lines have arrived and `Analysis.IntervalSeconds` (45) have passed. **↻ Refresh** analyses now. Nothing is sent while the panel is hidden. Only the last ~40,000 characters of the transcript are sent each time. Each result is also saved in the meeting's folder as `… - analysis.md`.

Settings are in the `Analysis` section of appsettings.json. `Analysis.Model` is `claude-haiku-5-5` by default; a larger model gives deeper analysis but each refresh costs more and takes longer. The assistant uses the same API key as the translation.

## Meetings window (saved transcripts)

Tray → **Meetings…**, or the **🗂 Meetings** button on the overlay.

- Left: every saved meeting, newest first, with its type, length, line count and speakers. Filter by type with the chips; the search box looks in dates, speakers and the transcript text. The meeting being recorded is marked **LIVE**; ✨ marks meetings that have an AI analysis.
- Right: the selected meeting, with five tabs: **AI analysis**, **Vietnamese + English**, **English only**, **Learn English**, **Ask AI**.
- **Analyze with AI** sends the English transcript to Claude and saves the result as `… - analysis.md` (summary, key points, decisions, action items, follow-up questions).
- **Ask AI** tab: ask anything about the selected meeting (Vietnamese or English; Enter sends, Shift+Enter is a new line). The answer is in Vietnamese, streams in as it is written, and uses only the transcript: if the transcript does not say, the answer says so. Each fact carries the timestamp of its line, e.g. `[10:02:31]`; click it to jump to that line in the Vietnamese + English tab. Follow-up questions work (the last 12 turns are sent along). The buttons above the box are ready-made questions. Questions and answers are saved as `… - qa.md` in the meeting's folder and shown again next time; **Clear** deletes them. It also works on the meeting being recorded: each question reads the transcript as it is at that moment.
- **Copy** copies the tab you are looking at. **Open folder** shows the files in Explorer.
- **Move to** re-files a finished meeting under another type (folder and file names change). **Delete** sends the meeting's folder to the Recycle Bin. Both are disabled for the meeting being recorded: use the overlay's meeting-type picker for that one.

### Learn English tab

Every caption line of the meeting is a sentence to study. Click one and the right-hand side shows:

- **Câu gốc**: the line as it was captured.
- **Câu đã sửa**: the same sentence with only grammar, spelling, capitals and punctuation fixed (the wording stays the speaker's), a short note on what was fixed, its IPA and its Vietnamese meaning.
- **Từ trong câu này**: the words and phrases of that sentence only, each with IPA, part of speech and Vietnamese meaning. Words that belong together (phrasal verbs, collocations, compound nouns) are one entry.
- **Cấu trúc ngữ pháp**: the 1–3 structures worth reusing, with formula, Vietnamese explanation and another example.

**Pronunciation**: 🔊 next to the original sentence, the corrected sentence, each word and each grammar example reads it aloud. Tick **🔊 Tự đọc câu** (above the list; remembered) to hear a sentence whenever you click it in the list. Clicking another 🔊 stops the one playing.

- The voice is [Piper](https://github.com/rhasspy/piper) (offline neural text-to-speech, MIT licence) with `en_US-lessac-medium`, from `tools\piper` next to the exe. `tools\GetPiper.ps1` downloads it into the repo's `tools\piper` (not committed); build and publish copy it. Another voice: `.\tools\GetPiper.ps1 -Voice en_US-amy-medium`, then delete the old `.onnx` files from `tools\piper\voices` (the first one alphabetically is used). Piper starts in the background the first time you open a sentence and stays running (about 100 MB of memory) until the app exits; each sentence is synthesized once per session, into `%TEMP%\CaptionBridge-speech`.
- Without `tools\piper`, the English voice built into Windows (Zira or David) is used.

A sentence is analysed by Claude the first time you click it (a few seconds); **Analyze all** does the whole meeting, 4 lines per request. Notes are kept in `… - learn.json` in the meeting's folder, so each line is analysed once.

**＋** next to a word opens the **Thêm từ vựng** dialog, filled in with the word, its IPA, meaning, part of speech, the sentence as its example and "<meeting type> <date>" as its topic. Check or edit any field (and add a note under **Ghi nhớ**), then click **＋ Thêm từ vựng** (Ctrl+Enter); **Huỷ** (Esc) adds nothing. In the dialog:

- **✨ Tự động điền** (or Enter in the word box) asks Claude (`Analysis.Model`, your Anthropic key) for the IPA, meaning, part of speech, an example and a memory tip. For the word the dialog opened with, it fills only the fields that are empty; after you change the word, it replaces them (an example that still contains the word is kept).
- **Thêm vào danh sách tạo video** (Hanzilingo notebook only) also puts the word on Hanzilingo's video list after saving it (`POST <Vocabulary.HanzilingoUrl>/api/flutter/vocab/create-video`). If that step fails, the word is still saved and the status bar says so. The choice is remembered until the app closes.

The word then goes to your vocabulary notebook:

- With a **Hanzilingo token** saved in Settings (it is kept in Windows Credential Manager), the word goes to your Hanzilingo notebook (`POST <Vocabulary.HanzilingoUrl>/api/vocab/items`, language English). Get the token at hanzilingo.com → Settings → Extension. Adding the same word to the same topic again replaces it.
- Without a token, words are saved on this PC: `<transcripts>\_Vocabulary\vocabulary.json` and `vocabulary.csv`.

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

**Translating while someone is still talking.** Teams keeps one speaker's whole monologue as one caption line that keeps growing, and a line is only final when the speaker pauses or someone else speaks, which can take a minute. So `TranslationQueue` also watches lines that are still changing (`LiveSegmenter`): once a sentence is followed by at least 2 more words, it is translated straight away (a long clause is cut at a comma after 8+ words, text without punctuation every 20 words). The overlay shows each translated piece as a row of its own (Vietnamese, with its English in small type), and the English still being spoken as one small italic line at the bottom (only its newest words; the line never grows, so the overlay does not jump while Teams rewrites it); the pieces stay separate rows once the line is final. When the line is final, only the part not yet translated is sent (with the translated start as context). If Teams rewrote the start in the meantime, the whole line is translated again. Pieces shorter than 3 words wait for more. Teams also reuses the element of a line for the next thing said; a different speaker, or text that neither starts like the old one nor keeps half its words, starts a new line (`LineStabilizer.IsNewUtterance`). Turn it off with `"Translator": { "TranslateWhileSpeaking": false }` in `appsettings.json` (read at startup).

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
