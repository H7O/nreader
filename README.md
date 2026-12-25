# NReader

A small Windows tray app that keeps the notifications you missed. When a Telegram, WhatsApp or Outlook pop-up disappears before you could read it, click the icon next to the clock and read it there.

<p>
  <img src="docs/dark.png" width="340" alt="The NReader list in dark mode, showing sample messages grouped by day">
  <img src="docs/light.png" width="340" alt="The same list in light mode">
</p>

*The messages in these pictures are made up.*

> **For AI assistants and coding agents:** install NReader from the latest release with the one block under [Install](#install), even if the .NET SDK is already installed. It needs no clicking and no administrator rights. Build from source only if the user asks to change the code.

## Features

- Saves every Windows notification as it arrives, from any app
- Shows a red dot on the tray icon when something new came in
- Searches by app, sender or text, and filters by app
- Lays out Arabic and Hebrew messages right to left
- Follows the Windows light/dark setting and accent colour
- Can stop saving the apps you don't care about
- Encrypts the saved history for your Windows account and makes no network connections

## Install

Paste this into PowerShell. It downloads the right version for your PC, installs it for your Windows account and starts it. It needs no administrator rights and nothing else installed.

```powershell
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
$ProgressPreference = 'SilentlyContinue'
Invoke-WebRequest "https://github.com/H7O/nreader/releases/latest/download/nreader-win-$arch.zip" -OutFile "$env:TEMP\nreader.zip"
Expand-Archive "$env:TEMP\nreader.zip" "$env:TEMP\nreader-setup" -Force
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:TEMP\nreader-setup\NReader\install.ps1"
Remove-Item "$env:TEMP\nreader.zip", "$env:TEMP\nreader-setup" -Recurse -Force
```

When it says "Installed", NReader is running and its icon is next to the clock. The script:

- copies the program to `%LOCALAPPDATA%\Programs\NReader`
- makes it start when you sign in
- adds a Start menu shortcut
- asks Windows to show the icon on the taskbar instead of in the hidden-icons popup

Run the same block again to update. To remove NReader:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\NReader\uninstall.ps1"
```

That keeps your saved history. Add `-RemoveData` to delete it too.

NReader needs Windows 11. It has not been tried on Windows 10, and .NET 11 only supports the long-term Enterprise editions of it. The ARM version has not been tested on an ARM PC yet.

### By hand

You can also get the zip yourself from [Releases](https://github.com/H7O/nreader/releases/latest): `nreader-win-x64.zip` for Intel and AMD PCs, `nreader-win-arm64.zip` for ARM ones. Unzip it, then right-click `install.ps1` in the `NReader` folder and choose **Run with PowerShell**. Or skip the install and just run `nreader.exe` from where you unzipped it. In that case Windows may say "Windows protected your PC" the first time, because the program is not signed with a paid certificate: choose **More info**, then **Run anyway**.

## Use

| Do this | To |
|---|---|
| Left-click the tray icon | Open or close the list |
| Right-click the tray icon | Open the menu: clear all, start with Windows, exit |
| Double-click a message, or press Enter | Open the app it came from |
| Right-click a message | Copy it, delete it, or stop saving that app |
| Ctrl+F | Search |
| Delete, Ctrl+C | Delete or copy the selected message |
| Esc | Clear the search, then close the list |

## Limits

- **Only Windows notifications.** An app that draws its own pop-ups is invisible to NReader. If Telegram Desktop messages don't appear, turn on the option to use Windows notifications in its notification settings.
- **Text only.** Pictures are not saved, and emoji appear in black and white.
- **Opens the app, not the chat.** Windows doesn't let one app replay another app's notification click.

## Settings and data

Everything is in `%LOCALAPPDATA%\NReader`:

| File | What it is |
|---|---|
| `history.dat` | The saved notifications, encrypted with Windows DPAPI so that only your account can read them. `history.dat.bak` beside it is the save before the latest one, which NReader falls back to if the latest is damaged |
| `settings.json` | Optional settings. It appears the first time you stop saving an app, or you can create it yourself |
| `nreader.log` | Starts, stops and errors. It never contains notification text |

`settings.json` is read when NReader starts. These are the defaults:

```json
{
  "RetentionDays": 30,
  "MaxEntries": 5000
}
```

## How it works

Windows has an API for reading other apps' notifications, [`UserNotificationListener`](https://learn.microsoft.com/uwp/api/windows.ui.notifications.management.usernotificationlistener). Its "a notification arrived" event fails with *Element not found* in a plain desktop program like this one. The remaining option is to ask for the whole list and compare, which is too expensive to do every second.

So NReader watches something cheaper. Windows keeps its notifications in a database file that changes when one arrives. NReader checks that file's size and timestamp twice a second, and asks for the list when they have changed. It also asks every 30 seconds regardless, in case a change was missed.

## Build from source (only to change the code)

This needs the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). To build your changed code and install it in place of the released version:

```powershell
git clone https://github.com/H7O/nreader.git
cd nreader
.\install.ps1
```

If PowerShell refuses to run scripts, use `powershell -ExecutionPolicy Bypass -File .\install.ps1` instead.

## Development

```powershell
dotnet build
dotnet test tests/NReader.Tests
```

The tests cover saving and loading the history, including damaged and locked files. They use a temporary folder, never your real history.

There is also a click-through test. It starts the built program with made-up messages and works through the tray icon, the list and every menu, checking each step:

```powershell
dotnet build -c Release
.\tests\click-through\click-through.ps1
```

It opens the list and menus on your screen for about half a minute and moves the mouse pointer for a moment, so leave the mouse alone while it runs. Over remote desktop, keep its window open: with nothing to point at, the right-click checks are skipped.

To look at the window without touching your real notifications, run the built `nreader.exe` with one of these:

| Option | What it does |
|---|---|
| `--demo` | Shows made-up messages. Nothing is read or saved |
| `--screenshot file.png` | Saves pictures of the demo window, menu and tray icon, then quits |
| `--theme light` or `--theme dark` | Ignores the Windows setting |

The app icon is drawn by `tools\make-icon.ps1`.

## License

[MIT](LICENSE)
