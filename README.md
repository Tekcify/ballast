<div align="center">

<a href="https://ballast.tekcify.com"><img src="assets/logo.png" width="76" alt="Ballast app icon" /></a>

# Ballast

**A free, open-source RAM monitor and developer cache cleaner for macOS, Windows, Linux and WSL.**

[Website](https://ballast.tekcify.com) · [Install](#install) · [What you get](#what-you-get) · [FAQ](#faq) · [Contributing](#contributing)

[![CI](https://github.com/tekcify/ballast/actions/workflows/ci.yml/badge.svg)](https://github.com/tekcify/ballast/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-lightgrey.svg)
![macOS 14+](https://img.shields.io/badge/macOS-14%2B-lightgrey.svg)
[![Website](https://img.shields.io/badge/website-ballast.tekcify.com-0e0f12.svg)](https://ballast.tekcify.com)

<a href="https://ballast.tekcify.com"><img src="assets/preview.png" width="860" alt="Ballast RAM, CPU and disk monitor for Mac and Windows: see where your memory and storage go, and get it back" /></a>

</div>

Ballast lives in your Mac menu bar or Windows system tray. It shows which apps are using your memory and CPU, suggests what to quit when your computer slows down, and frees disk space by clearing caches you can safely lose, like Xcode DerivedData, `node_modules`, npm, Gradle and Homebrew.

<p align="center">
  <img src="assets/memory.png" alt="The Memory tab with a live memory graph, suggestions to quit and the last day of memory pressure" width="45%">
  &nbsp;
  <img src="assets/storage.png" alt="The Storage tab ranking caches biggest first" width="45%">
</p>

Your computer has plenty of RAM and it's still slow. Ballast sits in your system tray or menu bar, watches memory and disk, and tells you two things:

- **Which app is hogging memory**, and lets you quit it in one click.
- **Which caches you can delete** without breaking anything.

It never deletes anything you didn't tick and confirm.

## Install

Download it from [ballast.tekcify.com](https://ballast.tekcify.com), which picks the right file for your computer, or grab one here:

| Your computer | Download |
| --- | --- |
| Mac, Apple silicon or Intel, macOS 14 or later | [Ballast.dmg](https://cdn.tekcify.com/ballast/Ballast.dmg) |
| Windows 10 or 11, most PCs (beta) | [Ballast-windows-x64.exe](https://cdn.tekcify.com/ballast/Ballast-windows-x64.exe) |
| Windows 11 on Arm (beta) | [Ballast-windows-arm64.exe](https://cdn.tekcify.com/ballast/Ballast-windows-arm64.exe) |
| Linux or WSL, Intel or AMD (beta, terminal) | [Ballast-linux-x64](https://cdn.tekcify.com/ballast/Ballast-linux-x64) |
| Linux or WSL on Arm (beta, terminal) | [Ballast-linux-arm64](https://cdn.tekcify.com/ballast/Ballast-linux-arm64) |

The Mac app is signed by Tekcify Technologies and notarized by Apple, so it opens without a warning. Open the disk image and drag Ballast into Applications. The Windows build is in beta and not code-signed yet, so SmartScreen may ask you to confirm with **More info** then **Run anyway**. Open the exe and press **Install**: Ballast goes into your user folder with Start menu and desktop shortcuts, starts when you sign in, and can be removed from **Installed apps**. No admin password is needed. You can also choose **Run without installing**. You can check every file against [SHA256SUMS.txt](https://cdn.tekcify.com/ballast/SHA256SUMS.txt).

### Linux and WSL

Ballast on Linux is a terminal app. One line installs it into `~/.local/bin` and checks the download:

```bash
curl -fsSL https://cdn.tekcify.com/ballast/install.sh | sh
```

| Command | What it does |
| --- | --- |
| `ballast` | Memory, disk, the biggest apps and what to quit |
| `ballast watch` | The same, refreshing live |
| `ballast quit <app>` | Asks an app to quit; `--force` ends what ignores it |
| `ballast scan` | Lists caches and build output without deleting anything |
| `ballast clean` | Shows the safe items, asks, then clears them. `--rebuilds`, `--trash` and `--deep` widen it |
| `ballast tune` | Shows the limits Ballast fits to this machine, in Light, Balanced or Max mode |
| `ballast gate -- <command>` | Runs a heavy job once the machine has room (see below) |
| `ballast update` | Gets the latest version |

It needs a glibc based distribution such as Ubuntu, Debian or Fedora. In WSL the memory numbers cover your Linux environment, and Ballast never cleans anything outside your Linux home folder.

### Build it yourself

It takes about a minute.

| | Windows | Mac |
| --- | --- | --- |
| You need | Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | macOS 14 or later and Xcode 26 or later |
| Run | `git clone https://github.com/tekcify/ballast.git`<br>`cd ballast\windows`<br>`.\build.ps1` | `git clone https://github.com/tekcify/ballast.git`<br>`cd ballast/macos`<br>`./build.sh` |
| It lands in | Your user folder and the Start menu, no admin needed | Your Applications folder |

Either way, Ballast starts with your computer from then on. You can turn that off in Settings.

On Windows, click the tray icon to open it. If Windows tucks the icon into the overflow arrow, drag it onto the taskbar so it stays visible.

## What you get

**Memory.** A live breakdown of what's using your RAM, with apps grouped together so Chrome's dozens of helper processes show up as one row. Under "The move", Ballast suggests what to quit, based on how much an app uses, how long since you touched it, and whether its memory keeps climbing. It won't suggest anything the system needs, and it won't tell you to quit the app you're using unless things are critical.

Quitting asks nicely first: apps get their windows closed so they can save, and on Windows a console tool like a dev server gets Ctrl+C, just like pressing it in its terminal. Only what's still running after a few seconds is ended, and anything still showing a window, usually a "save changes?" prompt, is left for you. Before ending anything, Ballast checks the process is the same one it saw, since Windows reuses process IDs. Windows services never get a Quit button; Ballast points you to the Services app instead.

**A heads-up.** When memory runs low, Ballast tells you without stealing focus. On Windows a small card appears above the tray. On a Mac it drops out of the notch. Dismiss it and it stays quiet for 15 minutes, or snooze it for an hour.

**Storage.** One scan finds developer caches and ranks them biggest first: npm, pnpm, Yarn, Bun, pip, uv, Go, Cargo, Gradle, Maven, NuGet, Playwright, Xcode, Next.js, Turbo, Vite and more, plus temp files and the Recycle Bin or Trash. **Smart pick** ticks the safe ones for you.

**Open manager** gives the scan a window of its own. Results are sorted into caches, build output, dependencies, simulators and emulators, AI tool files, app data and your own files. Windows lists Android emulators and system images; simulators are Mac only. Pick any row to see what clearing it does, when you last used it and the biggest things inside it.

<p align="center">
  <img src="assets/storage-window.png" alt="The storage manager window with groups on the left, results in the middle and details for the picked item on the right" width="90%">
</p>

**Apps.** Every installed app with its size and when you last opened it. On a Mac it also finds the data each app keeps in your Library, flags apps you haven't opened in months, and uninstalls to the Trash so you can put anything back. On Windows, Uninstall opens the app's own uninstaller.

**Analyze.** A map of your home folder, biggest first. Drill into any folder, see your largest files, and move things to the Trash or Recycle Bin. Essential folders like Documents, Library and AppData are never offered.

**Battery.** Charge, time left, health, cycles, power draw and a graph of the charge, plus the apps working hardest. The tab only appears on a computer with a battery.

**A few extras:**

- A live graph of memory over the last 20 minutes, tinted where it got cooked. Put a small version of it in the menu bar or the tray icon if you like.
- **Make room** quits every app Ballast suggests in one go and tells you how much came back.
- An app that keeps leaking gets **Restart** instead of Quit, so you get the memory back without losing the app.
- **Last 24 hours** logs every time memory got cooked and which apps were heaviest, so the usual suspect stands out.
- Right-click any app to restart it, copy its process IDs or tell Ballast to never suggest quitting it.
- Ballast keeps an hourly record of free disk space and warns you when the disk is on track to fill up within two weeks.
- `⌘1` to `⌘6` switch tabs, `⌘F` filters apps and `⌘R` refreshes or rescans. On Windows it's `Ctrl` instead of `⌘`, and `F5` refreshes too.

## How it keeps your files safe

Every cache gets a tier:

| Tier | What it is | What happens |
| --- | --- | --- |
| Safe | Rebuilds itself | Deleted, and picked for you |
| Rebuilds | Costs a download or a rebuild | Moved to the Recycle Bin or Trash |
| Careful | Your real stuff | Moved to the Recycle Bin or Trash, never picked for you |
| Kept | Measured only | Never deleted |

On top of that:

- Ballast only deletes inside your home folder, apart from emptying the Recycle Bin or Trash when you pick it. Documents, Desktop, Pictures, OneDrive, `.git`, `.ssh` and AI assistant folders are always off limits. A project cache inside one of them, say a Next.js cache in a project on your Desktop, still shows up so you know the space is there, but it's listed as Kept and never ticked.
- A project with a running dev server keeps its cache. Ballast checks again right before deleting.
- Anything written to in the last 10 minutes is never picked for you.
- Every deletion is logged, so you can see exactly what went.

## Run heavy jobs one at a time

Type checks, test runs, builds and headless browsers each load the whole machine. When several terminals or AI coding agents start them at once, the machine can freeze. `ballast gate` holds a heavy job back until there is room, then runs it unchanged:

```sh
ballast gate -- npm test
ballast gate status        # what is running, what is waiting, and why
```

It waits while too many heavy jobs are running, while the load is above this machine's limit, or while free memory is low. The limits fit the machine through `ballast tune`, so an 8 GB laptop runs one job at a time and a 64 GB workstation runs three. Every call reads them afresh from Ballast's settings (Settings › Advanced › Heavy jobs in the app, or `gate.json` beside the app's other settings), so a mode or limit you change there applies to the next job. Heavy jobs started without the gate still count. The job's output and exit code pass straight through.

For Claude Code, turn it on in Settings › Advanced › Claude Code, or run `ballast gate setup` (`--dry-run` shows what it will change first, `--undo` takes it back). Heavy Bash commands then wait their turn and run exactly as written, so your permission rules still apply. The setup adds this to `~/.claude/settings.json`, with no limits of its own, and on a Mac links `~/.local/bin/ballast` to the copy inside the app so it updates with the app:

```json
"hooks": { "PreToolUse": [ { "matcher": "Bash",
  "hooks": [ { "type": "command", "command": "ballast gate hook", "timeout": 600 } ] } ] }
```

On a Mac the tool is inside the app. Link it onto your PATH once:

```sh
ln -sf /Applications/Ballast.app/Contents/Helpers/ballast /usr/local/bin/ballast
```

On Windows, `windows\build.ps1` installs it as `%LOCALAPPDATA%\Programs\Ballast\bin\ballast.exe`. Add that folder to your PATH once, then open a new terminal:

```powershell
[Environment]::SetEnvironmentVariable('Path', "$([Environment]::GetEnvironmentVariable('Path','User'));$env:LOCALAPPDATA\Programs\Ballast\bin", 'User')
```

## Check it without the UI

Ballast can print what it sees and exit. The storage check is a dry run and deletes nothing.

Windows (PowerShell):

```powershell
& "$env:LOCALAPPDATA\Programs\Ballast\Ballast.exe" --diagnostic snapshot | Out-Host
& "$env:LOCALAPPDATA\Programs\Ballast\Ballast.exe" --diagnostic scan | Out-Host
```

Mac (Terminal):

```sh
BALLAST_DIAGNOSTIC=1    /Applications/Ballast.app/Contents/MacOS/Ballast
BALLAST_DIAGNOSTIC=scan /Applications/Ballast.app/Contents/MacOS/Ballast
```

## FAQ

### What's the difference between memory, CPU and storage?

Memory (RAM) is what open apps are holding right now; when it fills up, your computer slows down. CPU is how hard the processor is working at this moment. Storage is your disk, where files and caches stay until something deletes them. Ballast shows all three: quitting or restarting a heavy app gives memory and CPU back, and clearing caches gives disk space back.

### Why is my computer slow when it has plenty of RAM?

Total RAM matters less than what's using it. A browser with dozens of tabs, a few Electron apps and a forgotten dev server can fill memory until the system starts compressing and swapping. Ballast groups each app's helper processes into one row, so you can see the real cost of Chrome, Slack or VS Code and quit the one you aren't using.

### How is Ballast different from Activity Monitor or Task Manager?

Activity Monitor and Task Manager list every process. Ballast groups them by app, suggests what to quit based on size, idle time and steady growth, quits apps gently so they can save, and adds a disk cleanup for developer caches that neither tool offers.

### Is it safe to delete Xcode DerivedData?

Yes. DerivedData is build output that Xcode recreates on the next build, so Ballast marks it Safe. The same goes for the npm, Yarn, Bun, pip, uv, Go, Homebrew and CocoaPods caches.

### How do I find which node_modules folders are using the most space?

Run a storage scan and open the Dependencies group. Ballast finds `node_modules` folders across your projects and ranks them by size. They're marked Rebuilds, so clearing one moves it to the Recycle Bin or Trash, and you get it back with `npm install`.

### Can it clean Docker, Android emulators or iOS simulators?

Yes, with care. Simulator caches are Safe. iOS simulator runtimes and Android system images can be downloaded again, so they're marked Rebuilds and go to the Trash or Recycle Bin. Android emulators and the Docker disk image hold your apps, images, containers and volumes, so they're marked Careful and never picked for you.

### Is Ballast free?

Yes. It's MIT licensed, needs no account and has no paid tier.

## Contributing

Bug reports, new cleanup targets and fixes are welcome on either platform. [CONTRIBUTING.md](CONTRIBUTING.md) explains the setup. Please report anything that could delete the wrong files privately, as described in [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE) © 2026 Tekcify Technologies Ltd
