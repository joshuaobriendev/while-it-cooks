# While It Cooks

Opens YouTube Shorts, Instagram Reels or X beside Claude Code while it works, and closes them when it's done.

![Animation: a prompt is sent, reels open at the right edge while Claude works, then close when Claude is done](docs/demo.svg)

<sub>Illustration, not a recording.</sub>

Send Claude a job. If it's still going after 10 seconds, a slim window opens at the right edge of your screen with the next site in the list. When Claude finishes, it dings, counts down from 3 and closes, and you're back at it.

## Install

You need Windows 10 or 11, [Claude Code](https://claude.com/claude-code) 2.1.139 or newer (desktop app or terminal) and a Chromium browser: Brave, Chrome, Edge or Vivaldi.

Open PowerShell and paste this:

```powershell
irm https://raw.githubusercontent.com/joshuaobriendev/while-it-cooks/main/get.ps1 | iex
```

It puts everything in `while-it-cooks` in your user folder. Run the same line again to update; your settings stay. [Read the script first](get.ps1) if you like, it's short.

Rather do it by hand?

```powershell
git clone https://github.com/joshuaobriendev/while-it-cooks.git
cd while-it-cooks
powershell -ExecutionPolicy Bypass -File install.ps1
```

Then type `reels login` to Claude. It opens your sites in a normal browser window so you can sign in once.

There is no .exe to download. The installer builds one on your PC from [reels.cs](reels.cs), using the compiler that already comes with Windows. It then adds five hooks to Claude Code's `settings.json` and keeps a backup next to it.

Keep the folder where it is afterwards. If you move it, run `install.ps1` again.

## Commands

Type one of these to Claude like a normal message. `reels off` is the one for when you need to lock in.

| Type | What happens |
|---|---|
| `reels help` | Opens the guide |
| `reels off` | Closes the window and keeps it off, even after a restart |
| `reels off 1h` | Off for an hour, or `30m`, or any time you like, then back on by itself |
| `reels on` | Brings it back |
| `reels` | Flips it |
| `reels ig`, `reels x`, `reels shorts`, `reels tiktok` | Sticks to that one. Any site in your `config.json` works by name too, like `reels duolingo` |
| `reels mix` | Goes back to all your sites in turn |
| `reels good` | Stretches and flash cards instead of a feed. You can add your own cards |
| `reels saved` | Only your own saved reels. Needs `saved` in the settings below |
| `reels login` | Opens your sites in a normal window so you can sign in |
| `reels stats` | How often it's opened, how long you've watched and how often you shut it yourself |
| `reels card` | Your last 7 days as a picture you can post |
| `reels reset` | Forgets where you moved the window |

Your PC catches the message before it gets to Claude, so it doesn't use any of your usage.

## How it behaves

- **Tells you it's closing.** A bar counts down from 3 with one ding. Send another prompt and it stays.
- **Several chats at once.** The window stays until every chat is done.
- **Leaves your other windows alone.** It never minimises or moves them, and it hands keyboard focus back after it opens. It does sit on top of whatever is at that edge of the screen.
- **Remembers its spot.** Drag or resize it once and it opens there next time, on any screen.
- **Your own logins.** It opens in your normal browser profile, without tabs or an address bar.
- **Closed it yourself?** It stays closed until your next prompt.
- **Only when you're there.** It won't open unless Claude is in front and you've touched the PC in the last 30 seconds, so scheduled jobs don't set it off.
- **Needs you?** If Claude asks for permission or has a question, the window closes. It comes back once you've answered, whatever you said yes to has finished, and Claude has been going again for 10 seconds.
- **Hides from recordings and games.** It stays shut while OBS, Streamlabs, Xbox Game Bar recording or a Zoom share is running, or something is full screen. It can't see a screen share in Discord, Teams or a browser, so type `reels off 1h` first.
- **Ten minute limit.** It closes after that even if Claude is still going.

## Settings

Edit `config.json`. Changes apply from your next prompt.

| Setting | Default | What it does |
|---|---|---|
| `sites` | Shorts, Reels, X | Opened in turn, one each time. Any web address works, with its `https://`. `"good"` adds the stretches and flash cards |
| `delaySeconds` | `10` | How long Claude has to be working first |
| `minShowSeconds` | `3` | Shortest time the window stays up |
| `maxMinutes` | `10` | Longest time the window stays up |
| `countdownSeconds` | `3` | The countdown before it closes. `0` for none |
| `sound` | `true` | The ding |
| `saved` | empty | Your saved reels page, like `https://www.instagram.com/YOURNAME/saved/` |
| `hideWhenRunning` | OBS, Streamlabs, Zoom share, Game Bar | It stays shut while one of these programs is open. Use `[]` if you want to film it with OBS |
| `width` | `460` | Window width, until you resize it yourself |
| `browser` | `"auto"` | `auto`, `brave`, `chrome`, `edge`, `vivaldi`, or a full path |
| `apps` | common terminals and editors | Programs you run Claude Code in, as named in Task Manager's Details tab without `.exe` |

## Privacy

No accounts, no tracking, and it makes no network requests of its own. It only asks your browser to open a page. To notice when you press stop, and when Claude carries on after a question, it checks new lines in that chat's transcript file on your PC. Nothing from it is saved or sent. Flash cards you add stay in your browser. `reels.log` holds which site opened, when it opened and closed, and any errors. `reels stats` is added up from that, on your PC.

## If something's off

- **Nothing opens.** Restart Claude Code, then check `.\reels.exe status` and `reels.log`. If you use an unusual terminal, add it to `apps`.
- **It stopped opening.** Is OBS open? It hides from that on purpose. `reels help` has the rest.
- **The first message is slow.** The background program takes about two seconds to start. After that it adds around half a second per message. It quits after four idle hours.
- **Mac or Linux?** Not supported. [claude-brainrot](https://github.com/unoptimal/claude-brainrot) does something similar on Mac.

## Uninstall

```powershell
powershell -ExecutionPolicy Bypass -File uninstall.ps1
```

Then delete the folder.

## Changing the code

The app is `reels.cs` and its three pages are in `pages`. Run `build.ps1`, then `node test.mjs`. The tests use pretend windows, so nothing pops up.

## Credit

The idea comes from [doomscroller](https://github.com/Gurugokul05/doomscroller) by Gurugokul05 and [claude-brainrot](https://github.com/unoptimal/claude-brainrot) by unoptimal. This is a separate build, made with Claude Code.

Not affiliated with Anthropic, Meta, X or YouTube. [MIT licence](LICENSE).
