# Ballast for Chrome

A Chrome extension that lists every Chrome process and tab with what it costs in memory, suggests what to cut using the same Advisor as the desktop apps, and frees it: gently first, by force only when nothing you can see is left in the process.

No dependencies and no build step. The folder is the extension.

## Install

1. Open `chrome://extensions` and turn on **Developer mode**.
2. Click **Load unpacked** and pick this `chrome` folder. From WSL, either point Chrome at `\\wsl.localhost\<distro>\home\<you>\...\ballast\chrome` (not tested yet) or copy the folder (under 200 KB) to a Windows path.
3. Pin Ballast from the puzzle-piece menu. The manifest suggests `Alt+Shift+B` to open it; Chrome skips a suggested shortcut that clashes, and you can set one at `chrome://extensions/shortcuts`.

## Two modes, picked by what Chrome allows

| | Chrome Dev and Canary | Chrome Stable and Beta |
| --- | --- | --- |
| API | `chrome.processes` (Dev channel only, per Chrome's docs) | `chrome.tabs` and `chrome.system.memory` |
| You see | Every process: tabs, extensions, GPU, network and storage services, workers, with private memory and CPU | Every tab, ranked by how long you have left it, plus system memory |
| Free it | Discard, then end what Chrome kept running; End process | Discard, Close |

On Stable, expect Chrome to flag the `processes` permission as needing the Dev channel; the panel checks for the API at runtime and switches to tabs when it is missing. The automated tests cover tab mode by hiding `chrome.processes` in Chrome for Testing.

## How Ballast's logic maps onto Chrome

The scoring is a port of `Advisor.ProcessAdvice` from the desktop apps (`windows/src/Ballast.Core/Memory/Advisor.cs`), in [`src/core/advisor.js`](src/core/advisor.js):

| Desktop Ballast | Chrome |
| --- | --- |
| App group | One Chrome process (or one tab on Stable) |
| Score = GB held | Same: private memory in GB |
| Frontmost app is skipped unless memory is critical | The active tab in the focused window, same rule |
| Idle ≥ 20 min ×1.6 | Same, from Ballast's own "last touched" tracking, falling back to `tab.lastAccessed` |
| Hidden ×1.2 | Every tab in a minimized window |
| Steady growth ×1.5, "kinda sus" | Same `GrowthTracker`: 16 samples, at least 6 over more than a minute, never shrinking |
| System-owned helper ×0.4 | A process with no tab of its own (extensions, workers) |
| Transient ×0.3 | Service workers and workers |
| Holds live state ×0.5 | A tab playing audio, or one marked not to be discarded |
| (new) | Pinned ×0.7 |
| Top 3 suggestions | Same, with "Show N more" |

The heads-up policy (two strained samples or one critical, 15-minute cooldown, escalation breaks through it, snooze for an hour) is a port of `HeadsUpPolicy`, and its tests are ported case for case.

### What "Discard" does

Ballast's desktop quit asks nicely, waits, and ends only what is still running and showing nothing. In Chrome:

```
chrome.tabs.discard(each tab)        tab stays in the strip, reloads when clicked
        │
   wait 2.5–3 s
        │
chrome.processes.getProcessInfo      look again
        ├─ gone                      done
        ├─ only discarded tabs left  Chrome kept it alive: End it (it serves nothing you can see)
        ├─ still has a tab you're on left for you
        └─ frames for other tabs     left alone
```

The "kept alive" branch is not hypothetical. On Chrome for Testing 158 (headless, Linux) a discarded tab's renderer kept its full private memory, 297 MB, for the 12 seconds we watched, while the tab reported `discarded: true`. Ending it was verified safe: the tab stayed discarded and loaded normally when clicked.

### What "End process" does

Two clicks. Before ending, Ballast re-reads the process and refuses if the OS pid or type changed. On Chrome for Testing 158 we saw Chrome reuse its internal process id when a tab's renderer was relaunched, so the id alone does not prove it is the same process. After `terminate()` it looks again rather than trusting the return value, which came back `false` on Linux even when the renderer was gone. The browser process, Chrome's own toolbar renderer and Ballast itself never get an End button.

## Interface

The panel is Ballast's own Memory tab, ported: the same 404 pt panel and 16 pt gutter, Aspekta type, the fixed data colours, the quiet tinted buttons (24 pt high, 6 pt corners) and the bottom tab bar.

- **The summary is pinned**: Chrome's memory, the meter and a row of wide, short stat cards (System, CPU, Tabs, Idle, and Processes on Dev and Canary). The row is wider than the panel; resting the pointer near an edge glides it that way. CPU is the whole machine's, from `chrome.system.cpu`, so it works on every channel.
- Below it, each section's header sticks while you scroll through that section:
  - the history chart (tinted where memory got cooked, with a placeholder while the first readings come in) and legend. The chart is kept across Chrome restarts, for 30 minutes, as the Mac app keeps it across relaunches;
  - **The move**, where Make room asks before it discards;
  - **Last 24 hours**: how often memory got cooked, for how long, and the usual suspect, with the episodes and a file of spike snapshots;
  - **Who's eating RAM**, where right-clicking a row discards it, ends it, copies its process ID or stops Ballast suggesting it;
  - **Heavy apps**: sites from the shared [heavy-apps sheet](../shared/heavy-apps/heavy-apps.json), such as Figma, Google Docs, Slack or a local Jupyter, with their memory, what helps in the browser, and a one-click (confirmed) "put its other tabs to sleep". Only sites using 1 GB or more get a row, as on the Mac and Windows; in tab mode, with no figures, every site stays. Resting on a row reveals its detail, one row at a time, and opens a Close slot that closes the site's tabs after a "Sure?" (Ctrl+Shift+T, or ⌘⇧T on a Mac, brings them back).
- Settings add a **Checkup** line for Chrome's Memory Saver, **Storage** to clear Chrome's cache, and **Freed so far**. Light and dark follow the system. `Ctrl/⌘+1` and `+2` switch panes, `Ctrl/⌘+F` or `/` filters, and `Alt+Shift+B` (suggested) opens the panel.

Type is [Aspekta](https://github.com/ivodolenc/aspekta), the typeface the Mac app bundles, and icons are [Lucide](https://lucide.dev) 1.86.0. Both are bundled so the panel works offline and under the extension's default content security policy. Licences are in [`licenses/`](licenses/).

## Permissions

| Permission | Why |
| --- | --- |
| `processes` | Per-process memory, CPU and End process (Dev/Canary only) |
| `tabs` | Tab titles and URLs, discard and close |
| `system.memory` | Total and available RAM for the meter and pressure |
| `storage` | Settings, and growth and idle history between service worker wake-ups |
| `alarms` | Sampling every 30 seconds while the panel is closed |
| `notifications` | The heads-up when memory runs low |
| `system.cpu` | The CPU card and spike snapshots: the whole machine's processor use |
| `browsingData` (optional, asked for on the first Clear) | Clearing Chrome's cache from Settings › Storage |
| `management` (optional, asked for on Check my extensions) | Listing extensions that run on every site |
| `favicon` | Tab icons from Chrome's cache, without fetching them from the web |

Nothing leaves your machine. Spike snapshots name sites by host only, never a page title or address, and are saved only when you click Save.

## Tests

```sh
npm test                                               # advisor, growth, heads-up, model (Node 22, no install)
CHROME=/path/to/chromium OUT=/tmp/shots node tests/e2e.mjs   # real browser, about 5 minutes
```

The end-to-end run loads the extension unpacked into Chromium or Chrome for Testing (branded Chrome 137+ ignores `--load-extension`), opens an idle page, a 260 MB page and a page that leaks 72 MB a minute, and drives the panel over the DevTools protocol: process list, Make room, End process with the stale-pid guard, the Stable fallback, leak detection, Never suggest with Undo, and settings. `LEAK_WAIT_MS` shortens the leak wait and `EXTRA_FLAGS` passes extra Chromium switches.

## Known limits

- Per-process memory exists only where Chrome exposes `chrome.processes`. On Stable no extension API reports a tab's memory, so Ballast does not show one.
- Extensions can't read Chrome's own settings, so the Memory Saver line links to Chrome's Performance settings rather than saying whether it is on.
- Chrome doesn't report the cache's size to extensions, so Clear doesn't say how much it freed, and Freed so far counts cache clears rather than bytes.
- Memory pressure uses available memory only (below 12% warning, below 5% critical), the same thresholds as Windows Ballast. Chrome does not expose commit charge.
- Chrome's toolbar renderer is recognised by its English task title (`Tool: …`). Other UI languages may show it as a plain renderer.
- The automated end-to-end run uses Chrome for Testing 158, headless, on Linux.
