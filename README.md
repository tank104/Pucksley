# Pucksley

A voice assistant you can hold: the round **Waveshare ESP32-S3-Touch-AMOLED-1.75C** "puck" listens with
its own microphones, answers out loud on its own speaker, and shows the conversation on its round
screen. Behind it, the **Pucksley hub** runs Claude with tools, so the same conversation can answer
questions, search the web, and run the house: Sonos rooms and Spotify, the TV, smart plugs, Home
Assistant, the underfloor heating, timers and reminders, and the PC it runs on (Windows or Linux).

The puck needs no PC. It joins your Wi‑Fi and finds the hub on the network. The hub runs around the
clock in Docker on the NAS (or as a tray app on the PC, Windows or Linux). When no hub is reachable at all, the puck
still answers questions: it calls Claude and a cloud speech service itself (**direct mode**). The
PC app can lend the NAS hub just this PC's controls.

```
 ┌──────── the puck (ESP32-S3, ESP-IDF) ────────┐   Wi-Fi: WebSocket   ┌──────────── Pucksley hub (.NET 10) ─────────────┐
 │ mics → 16 kHz audio ───────────────────────▶ │ ───────────────────▶ │ voice: end-of-speech → speech-to-text           │
 │ speaker ◀── streamed speech                  │ ◀─────────────────── │ Claude (tools, web search) → text-to-speech     │
 │ round screen: assistant · home · controls ·  │   or USB (setup)     │ plugins: Sonos · Spotify · TV · plugs · HA ·    │
 │ timer · status · confirm · setup             │                      │ heating · weather · timers · memory · MCP ·     │
 │ dial · touch · lift-to-talk                  │                      │ custom actions · this PC (Windows, Linux)       │
 └──────────────────────────────────────────────┘                      │ web page: setup, plugins, chat, voice test      │
                                                                        └──────────────────────────────────────────────────┘
```

![Six of the puck's faces: what's playing, the assistant answering with its talking face, the Kitchen Sonos, the heating, a lamp, and a pasta timer](docs/faces.png)

*What's playing, the assistant answering (its talking face, a frame of a real reply from Openspline), the
Kitchen Sonos, the heating, a lamp, and a timer. The rest are drawn by the firmware's desktop simulator
(`firmware/tools/sim`), which renders every face.*

## What it does

| On the puck | What happens |
|---|---|
| **Tap** (or **lift it up**) and talk | It listens (the rings follow your voice), notices when you stop, and answers out loud. Put it down to send early. |
| Tap while it's thinking or talking | Interrupts, and listens again. Hold to cancel. |
| It asks you something | It keeps listening for your answer, no tap needed. |
| Turn while it talks | The speaker volume. |
| **Home** face | What's playing in the room this puck is in (Sonos room, Spotify or the PC). Turn for volume, tap to play or pause, swipe for the next or previous track, hold to mute. |
| **Controls** face | Dials from the plugins: a Sonos room's volume, the heating setpoint, a lamp, "TV off". |
| **Widgets** face | Cards from the plugins, at a glance: the pool's temperature with its pumps, spa heating and acid dosing; the spa's thermostat, where turning the puck sets the temperature. Swipe between them. |
| **Timer** face | Timers you set by voice count down here; turn and tap to set one by hand. |
| Something drastic ("shut down the PC") | The puck asks first: turn for Yes or No, then tap. |
| **Side button** | Picks a face (Assistant, Home, Controls, Widgets, Timer, Status, and three toys): turn the puck, run a finger round the rim (clockwise for the next) or swipe, then tap. In the hand, twist it (keep it twisted to keep going). Hold the button to power off. |
| Leave it alone on battery | After 5 minutes unused it sleeps: Wi-Fi, screen and sound off, only the motion sensor awake. Pick it up (or press BOOT) and it's back in a second or two, listening if *Lift to talk* is on. A knock on the desk doesn't wake it for long. It stays awake while a timer runs, and never sleeps on USB power. *Sleep after* in the puck's settings. |

Things to try: *"What's the weather doing this afternoon?"*, *"Play Massive Attack in the kitchen."*, *"Turn
the lounge down a bit."*, *"Group the kitchen with the study."*, *"Set a timer for pasta, ten minutes."*,
*"Remind me at five to call Mum."*, *"Turn the heating up half a degree."*, *"Turn off the downstairs TV."*,
*"Add milk to the shopping list."*, *"What's on my screen?"*, *"Switch the PC to my headphones."*,
*"How warm is the pool?"*, *"Set the spa to 38."*,
*"Remember that the bins go out on Tuesday nights."*

## Where things run

| What | Needs | Why |
|---|---|---|
| Questions, conversation, web search | the internet only | Claude is a cloud service. With no hub the puck asks it directly. |
| Spotify | the internet only | Spotify's Web API plays on any Connect device, Sonos speakers included. Runs on the hub. |
| Underfloor heating | the internet only | Your UFH controller is an Azure API. Runs on the hub. |
| Weather, timers, reminders, memory | the internet / the hub | Runs on the hub. Timers set on the puck's Timer face work with no hub too. |
| Sonos rooms, grouping, volume, TV input | **a hub at home** | Sonos is controlled on the local network (its cloud API would need a Sonos developer app). |
| Shelly relays, Kasa/Tapo plugs | **a hub at home** | Local HTTP (Shelly Cloud exists, but it's slower and rate-limited). |
| Samsung / LG TV | **a hub at home** | The local remote-control connection, plus Wake-on-LAN to turn it on. |
| Home Assistant | **a hub at home** | Its local address (unless you have Nabu Casa). |
| SplashMe pool, spa heat controller | **a hub at home** | Their local APIs on the LAN. |
| The PC: volume, apps, media, power | **the PC app** | Only the PC can do these. |
| Local Whisper / Piper speech | **a hub** | They run on the hub's CPU. |

So the recommended setup is: **the hub on the NAS** (always on), **the pucks** (they fall back to
direct mode if the NAS is off), and **the PC app** sharing only the PC's controls with the NAS hub.

## Setting it up

### 1. Run the hub

#### On a Windows PC

In PowerShell:

```powershell
irm https://raw.githubusercontent.com/tank104/Pucksley/main/scripts/install.ps1 | iex
```

That downloads the [latest release](https://github.com/tank104/Pucksley/releases/latest), installs
it in `%LOCALAPPDATA%\Programs\Pucksley` with a Start menu entry, and starts it (nothing else to
install: it brings its own .NET). A tray icon appears and the hub's page opens at
<http://127.0.0.1:8765>. (From another computer, use the link with `?key=` that the tray menu and
the log show.) Tick *Start with Windows* in the tray menu to have it there every time. Allow it
through Windows Firewall on private networks when Windows asks, so the pucks can reach it.

- **Updating:** run the same line again. It stops the hub, swaps the new copy in and starts it;
  settings (`%APPDATA%\Pucksley`) stay.
- **By hand:** download `Pucksley-windows-x64.zip` from the release, unpack it somewhere to keep, and
  run `Pucksley.exe`.
- **From source:** `dotnet run --project hub/src/Hosts/Pucksley.Tray`, or `./scripts/build.ps1 -HubOnly`
  and run `dist/Pucksley/Pucksley.exe` (or `scripts\install.ps1 -From dist\Pucksley` to install that).

#### On a Linux PC

```bash
curl -fsSL https://raw.githubusercontent.com/tank104/Pucksley/main/scripts/install.sh | bash
```

That downloads the latest release (x86-64 or ARM64), installs it in `~/.local/share/pucksley` and the
app launcher, and starts it (nothing else to install: it brings its own .NET). The same tray icon
appears wherever the desktop has a tray (KDE, Hyprland and Omarchy, Sway bars, GNOME with the
AppIndicator extension; on Omarchy it's behind the bar's ‹ until you pin it), and the page opens at
the same address. Tick *Start at login* in the tray menu to start it with the desktop; where the
desktop runs on systemd (Omarchy, GNOME, KDE) that also starts it again if it ever crashes.

- **Firewall:** pucks connect on port 8765. Omarchy's firewall (ufw) blocks it until you allow it:
  `sudo ufw allow from 192.168.0.0/16 to any port 8765 proto tcp`.
- **Updating:** run the same line again. It stops the hub, swaps the new copy in and starts it;
  settings (`~/.config/pucksley`) stay.
- **By hand:** download `pucksley-linux-x64.tar.gz` (or `-arm64`) from the release, unpack it and run
  `./install.sh` in the `pucksley` folder.
- **From source:** `./scripts/build.sh --hub-only --install` builds and installs it the same way
  (`git pull --ff-only` first to update), or `dotnet run --project hub/src/Hosts/Pucksley.Linux` while
  developing.
- **Moving from the Windows app:** `scripts\export-settings.ps1` on the Windows PC packs its settings,
  keys and puck pairings into a zip for the Linux PC; the pucks follow without re-pairing.

What it needs from the desktop, and what works on which one, is in [docs/LINUX.md](docs/LINUX.md).

In the page:

- **Assistant**: paste your Anthropic API key. The model defaults to `claude-opus-5-5` at low effort,
  which keeps spoken answers quick.
- **Voice**: choose how it hears you and how it speaks.
  - Recommended (the same pair as Maths Tutor): **Deepgram** (Nova-3) to hear you and **Azure** to
    speak, with Australian `en-AU-AnnetteNeural` as the default voice. Add their keys on the
    Plugins page, then pick them here. Both also work in direct mode.
  - *Speech recognition*: **Whisper (on this computer)** works without a key; it downloads its model
    (142 MB) on first use, but it's slow on a NAS's CPU. **Deepgram** is fast and accurate on short
    commands; list names it might mishear (rooms, people, places) under *Names to listen for*.
    OpenAI (or Groq through it), Azure and ElevenLabs are there too.
  - *Voice*: **Windows voices** work immediately (on Linux, **eSpeak NG** does, if it's installed: a
    robot's voice), but OpenAI, ElevenLabs and **Azure** sound far better.
    Azure also has New Zealand voices (`en-NZ-MollyNeural`, `en-NZ-MitchellNeural`).
  - Use **Talk** in the page to try the whole loop with your browser's microphone before the puck is
    set up.
- **Household**: where you live (for weather and local answers), the time zone, and a few lines
  about the home (who lives here, which speaker is where). Claude reads them on every question.

### 2. Flash the puck

Plug the puck into the computer with a USB-C cable. If it doesn't show up, hold its BOOT button while
plugging it in. On Linux it's `/dev/ttyACM0`, and your user needs to be in the group that owns it
(`uucp` on Arch and Omarchy, `dialout` on Debian, Ubuntu and Fedora).

**From your browser** (Chrome or Edge, nothing to install): open <https://www.pucksley.com/flash/>,
press *Connect*, pick the puck. It flashes the latest release. On a puck that's never had Pucksley,
let it erase the board first.

**Or with esptool**: download `pucksley-firmware.zip` from the
[latest release](https://github.com/tank104/Pucksley/releases/latest), unpack it, and in the
`pucksley-firmware` folder:

```bash
pip install esptool
python -m esptool --chip esp32s3 -p COM5 write_flash @flash_args    # your port: COM5, /dev/ttyACM0…
```

Flashing an update this way keeps the puck's Wi‑Fi and its pairing with the hub.

**Or build it yourself** (ESP-IDF 5.5):

```powershell
cd firmware
idf.py set-target esp32s3        # once
idf.py -p COM5 flash
```

To keep a copy of what's on the board first (all 16 MB):
`python -m esptool --chip esp32s3 --port COM5 read_flash 0 0x1000000 board-backup.bin`.

**After that, over Wi‑Fi.** A puck on Wi‑Fi takes new firmware through the hub: *Pucks → Update
firmware…* in the hub's page (pick `firmware/build/pucksley.bin`), or `./scripts/ota.sh [puck]` on
the hub's machine. The puck downloads it from the hub, checks it, restarts into it, and keeps it
once the hub welcomes it back; if the new firmware can't get there (no Wi‑Fi for 5 minutes, or a
crash first), it goes back to the old one. Pucks flashed before 9 December 2026 need one USB flash
first, for the bootloader that can go back.

### 3. Get it on Wi‑Fi and approved

- **Plugged into the hub PC by USB:** the hub trusts it straight away, and it appears in the page under
  **Pucks**. Use *Wi‑Fi setup over USB* there to send it your network. It joins, finds the hub on its
  own (mDNS), and switches to Wi‑Fi.
- **Without a PC:** a puck with no Wi‑Fi opens its own network, **Puck‑XXXX**. Join it from your phone
  (the puck shows a QR code) and the setup page opens; otherwise go to 192.168.4.1. Pick your
  network, type the password, and the puck joins it and finds the hub. The puck then shows a three-digit
  code, and the hub's page asks you to approve it with the same code.

Give each puck a **name** and a **room** in the page: "turn the music down" from the kitchen puck
then means the kitchen speaker.

## Plugins

| Plugin | Setup | Notes |
|---|---|---|
| **Sonos** | Nothing: finds your speakers on the LAN | Rooms, volume, grouping, favourites, TV and line-in, sleep timer, announcements, Spotify on Sonos. Single Spotify *tracks* on Sonos need your Sonos Spotify account number: add any Spotify playlist to Sonos Favourites once, and the hub learns it. |
| **Spotify** | Create an app at [developer.spotify.com](https://developer.spotify.com/dashboard) (Web API), add the redirect URI shown on the plugin's card (`http://127.0.0.1:8765/plugins/spotify/callback`), paste the Client ID, then click **Connect** | Search and play anything on any device, including Sonos rooms. Also queue, like, shuffle, transfer, and "what was that song?". Needs Premium. |
| **Smart TVs** | Add the TV (type, IP, MAC for power-on) and click **Pair**; accept on the TV | LG webOS, Samsung (Tizen), Roku. One was found on your LAN: "[TV] Downstairs Samsung" at 192.168.1.18. |
| **Smart plugs** | Add each plug (type and IP); Tapo/Kasa need your TP-Link login | Shelly (Gen1 to Gen3), TP-Link Kasa, Tapo, or any on/off URL. Seven Shelly Gen3 relays were found on your LAN; name them here. |
| **Home Assistant** | URL and a long-lived access token | Find and control anything, scenes and scripts, plus "ask Home Assistant" for whatever the tools don't cover. |
| **Underfloor heating** | Your UFH API URL and a token | Status, the house setpoint (or a change relative to it), zone overrides and offsets, history. The API takes Clerk JWTs: give the dashboard's JWT template a long lifetime, then in the dashboard's browser console run `await Clerk.session.getToken({ template: '<template name>' })` and paste the result. |
| **SplashMe pool** | The controller's IP address (its LAN API needs firmware 2.5.46 or newer), and which outputs are the spa pump and spa heating: their numbers as the SplashMe app counts them (from 0), or their names | A **Pool** card on the Widgets face: the water temperature, pH and ORP, the pool pump, the spa pump, spa heating and acid dosing (red when the acid runs low). *"How's the pool?"* It only reads, and reading needs no key; the controller's envelope key (optional) checks what it reads and lets you name the outputs. |
| **Spa heat controller** | Its IP address, and its web password to set the temperature | For the ESP32 spa thermostat that heats a spa through a SplashMe controller. A **Spa** card: the spa's temperature on a gauge with the set temperature marked, heating, the pump and the power-price period. Turn the puck on the card to set the temperature (also a dial on the Controls face, and *"set the spa to 38"*). |
| **Weather** | Uses the household location | Open-Meteo, no key. Now, hourly and 7-day. |
| **Timers** | – | Timers, alarms (repeating too) and reminders, spoken and shown on the puck that set them. |
| **Orca** (hub on the PC running Orca) | – | Your coding-agent sessions: "anything waiting on me?", what's running and done. A banner and chime when a session starts waiting on you or finishes, and an "Agents" tile (press it to hear who needs you). Reads Orca's `orca` command-line tool every few seconds. |
| **Memory & lists** | – | "Remember that…" (always in Claude's context), plus shopping and to-do lists. |
| **Custom actions** | Define them on the plugin's card | No-code tools: call a URL (webhooks, Node-RED, IFTTT…) or run a script, with parameters. |
| **MCP servers** | Add a command or URL | Any Model Context Protocol server's tools become Claude's tools. |
| **This PC** / **PC audio** (the Windows and Linux desktop apps) | – | Volume, media keys, now playing, audio outputs, per-app volume, open apps and files, lock/sleep/shutdown (asks first), screenshot ("what's on my screen?"), clipboard, typing, dark mode. The same tools on both; on Linux some need a small program installed ([docs/LINUX.md](docs/LINUX.md)). |
| **Speech engines** | API keys on their cards | Deepgram (hearing), Azure, OpenAI (and compatible: Groq, local Speaches/Kokoro), ElevenLabs, local Whisper, Piper, Windows' voices, eSpeak NG on Linux. |
| **Talking face (Openspline)** | [Openspline](https://docs.openspline.dev/get-started/self-host) on a PC with an NVIDIA GPU | While Pucksley speaks, the puck shows a face animated live to the voice (about 24 frames a second, over Wi-Fi). Pick one of 20 faces on the plugin's page, or give it your own picture (front-on, looking at the camera, black background). A start command lets the hub run Openspline itself, and stop it after 15 minutes unused (set on the plugin's page) to free the GPU: it starts again when Pucksley next speaks, 10 to 35 seconds later. Without it the puck keeps its usual face. |

Writing your own: see [docs/PLUGINS.md](docs/PLUGINS.md). A plugin is a C# class whose methods carry `[Tool]`
attributes. Drop the DLL into the hub's `plugins` folder; for anything simpler, use Custom actions or an
MCP server.

## The hub on the NAS (Docker)

```bash
docker compose -f hub/docker-compose.yml up -d --build
```

Host networking is required (mDNS, Sonos discovery). Settings live in `hub/pucksley-data/`. On a
Synology with an Intel/AMD CPU (the "plus" models) the image runs as is: in Container Manager, create
a project from `hub/docker-compose.yml`. The container has everything except the plugins that
control a PC (they need the desktop app, on the PC itself).

### The PC's controls, with the hub on the NAS

1. On the PC, run the tray app (Windows or Linux). In its page (**Household → More than one hub**): turn off **Pucks
   connect to this hub**, turn on **Share this hub's tools**, and list `pc-audio` and `pc` under
   **Only these plugins**. Turn off the plugins you don't need on the PC (Sonos and the rest run on
   the NAS). The page then shows an address (`http://<PC>:8765/mcp`) and a key line.
2. On the NAS hub's page: **Plugins → MCP servers → add a server**: name `pc`, transport `http`,
   that address, and the key line under **Headers**.
3. Allow the tray app through Windows Firewall when Windows asks (private networks); on Linux, open
   port 8765 if a firewall is on (`sudo ufw allow 8765/tcp`). Give the PC a fixed address in the
   router so the link keeps working.

Claude on the NAS hub then sees the PC's tools (as `mcp_pc_…`); anything drastic, like shutting the
PC down, is still confirmed on the puck.

## When the hub is off (direct mode)

With an Anthropic key and a cloud speech service set up on the hub (**Voice**: Deepgram, OpenAI,
Groq through OpenAI speech, ElevenLabs or Azure), the hub gives each puck a copy when it connects over Wi-Fi.
From then on, if the puck can't reach a hub, tapping still works: it listens, transcribes through
the cloud, asks Claude (with web search) and answers in the cloud voice. The idle face says
*No hub · questions only*, and the Status face *talking to Claude directly*. Home control, music
and the PC wait for the hub. Settings: **Assistant → When the hub is off**.

The keys are kept in the puck's flash and travel over your local network, so use keys you can revoke
(an Anthropic key with a spending limit, say). Local Whisper and Piper can't be used this way: they
only run on the hub.

## Repository layout

| Path | What |
|---|---|
| `docs/PROTOCOL.md` | The puck ⇄ hub protocol (JSON over WebSocket or USB serial, plus 16 kHz audio) |
| `docs/PLUGINS.md` | How to write plugins |
| `docs/ARCHITECTURE.md` | How the pieces work inside |
| `docs/LINUX.md` | The Linux desktop app: what it needs, what works on which desktop, how it shares code with Windows |
| `firmware/` | ESP-IDF project. `main/hal` = board (display, touch, motion, power, the ES8311 speaker codec and ES7210 mic ADC); `main/hub` = Wi-Fi, mDNS, WebSocket, USB, setup portal, protocol; `main/ui` = the faces; `components/` = vendored SensorLib and XPowersLib; `tools/sim` = desktop renderer of the faces |
| `hub/src/Pucksley.Sdk` | The plugin SDK |
| `hub/src/Pucksley.Core` | The hub: pucks, voice pipeline, Claude agent, plugin host, web API and page |
| `hub/src/Plugins/*` | Built-in plugins (Music, Home, Utility, Speech), and the ones that control the PC: `Pc` is what Windows and Linux share (the tools Claude sees, name matching, the rules), `Windows` and `Linux` are each system's own half |
| `hub/src/Hosts` | `Pucksley.Tray` (Windows tray app), `Pucksley.Linux` (Linux desktop app) and `Pucksley.Server` (console / Docker) |
| `hub/tests` | Tests for each plugin project and the core |

## Building and testing

```powershell
./scripts/build.ps1                     # dist/Pucksley (self-contained hub) + dist/firmware
dotnet test hub/Pucksley.sln              # hub tests
cd firmware; idf.py build               # firmware
cd firmware/tools/sim; ./build.sh; ./build/sim.exe   # renders every face to tools/sim/out/*.png
cd firmware/tools/test; ./run.sh        # desktop tests for the firmware's plain logic
```

On Linux, `./scripts/build.sh` does the same (`dist/pucksley` + `dist/firmware`; `--hub-only`,
`--firmware-only`, `--install`). The solution builds whole on either system: the Windows projects
compile on Linux and the Linux ones on Windows, and `dotnet test hub/Pucksley.sln` runs the tests
that can run there (the Windows plugins' own tests need Windows, the Linux ones Linux; what the two
share is tested on both). To build and test with `dotnet` on Linux you need the ASP.NET Core parts
of .NET 10 as well as the SDK: on Arch and Omarchy, `sudo pacman -S aspnet-runtime aspnet-targeting-pack`.

### Releasing

Releases are made by hand, from `main`. What a release holds: the Windows hub
(`Pucksley-windows-x64.zip`) and the Linux hub for x86-64 and ARM64 (`pucksley-linux-x64.tar.gz`,
`pucksley-linux-arm64.tar.gz`, each with `install.sh` inside), and the puck's firmware
(`pucksley-firmware.zip`), all with the version stamped in. The browser flasher on pucksley.com takes
its firmware from the latest release when the site is deployed.

1. **Merge what's going in.** The release is built from `main` as it is when the run starts.
2. **Pick the version.** Next after the [latest release](https://github.com/tank104/Pucksley/releases):
   the last number for fixes, the middle one for new features (`1.1.0` → `1.1.1` or `1.2.0`). To try a
   build first, use `1.2.0-beta.1` and tick *pre-release*: the install lines skip pre-releases, so only
   someone who downloads it by hand gets it.
3. **Run it:** **Actions → Release → Run workflow**, type the version (no `v`), *Run workflow*. Or from
   a terminal: `gh workflow run release.yml -f version=1.2.0` (add `-f prerelease=true` for a beta),
   then `gh run watch`. It runs the tests (all but the `Live` and `Integration`
   ones, which need a real desktop, speakers or downloads), then the builds, then the release.
4. **If it fails**, nothing is published (the release is made only once every build has passed).
   Open the failed job, fix it on `main`, and run it again with the same version. *Re-run failed
   jobs* is fine for a fluke, but it builds the same commit, so not for a fix.
5. **Check it:** the [release page](https://github.com/tank104/Pucksley/releases/latest) has the four
   files; then update a hub with its install line (above) and look at the version in its log
   (`pucksley --version` on Linux), and flash a puck (its Status face shows the version).
6. **Deploy the website**: in
   [www-pucksley-com](https://github.com/tank104/www-pucksley-com), merging to `main` only updates
   staging (<https://stg-www.pucksley.com>); **Actions → Deploy prd → Run workflow** puts it on
   <https://www.pucksley.com>. Do this after every release: the site's install lines fetch the release,
   and its flasher serves the firmware that was the latest when the site was deployed.

A bad release can be taken back with `gh release delete v1.2.0 --cleanup-tag` (the install lines then
fetch the one before it). Local builds (`build.sh`, `build.ps1`) say `1.0.0`: only releases carry a
real version.

## Status: what has and hasn't been checked

**Checked:**

- The firmware compiles under ESP-IDF 5.5.3 with no warnings (1.96 MB). Every face renders in the
  simulator. Direct mode's text, audio and streaming logic has desktop tests
  (`firmware/tools/test`, 67 checks).
- The hub builds, starts, and loads every plugin. About 1,200 tests pass: the core (146, with a fake
  Claude API and fake pucks end to end, direct mode setup, and tool sharing over real MCP) and every
  plugin project.
- The Docker image builds and runs on Linux x86-64 (local Whisper included).
- The Linux desktop app, on Omarchy (Hyprland): it starts, loads every plugin, and its icon and menu
  register with the tray. Read-only against the real PC: the volume and outputs (PipeWire), the open
  windows and which is in front, whether the screen is locked, the app list, the clipboard, system
  info, dark mode, a monitor's brightness over DDC, and screenshots. Media players are read and
  controlled over the session bus against a pretend player, and an app's own volume against a silent
  test stream, and a few small changes were made and put back (the volume, the audio output, the
  clipboard, the monitor's brightness). About 500 tests for the PC plugins' shared half, the Linux
  half and the app itself pass there, and so does every other hub test (about 1,550 in all).
- Run read-only against real devices: Sonos discovery and state (three rooms: an Amp with a TV, a
  One and a Move), Shelly and Samsung discovery, Windows audio and now-playing.
- Local Whisper transcribes a test clip in about half a second on this PC. Windows text-to-speech
  round-trips through speech recognition.

**Not yet checked, first things to try on the board:**

- **Never run on hardware.** The ESP-IDF port of the board layer: the I2C driver with SensorLib and
  XPowersLib, the new I2S driver, and USB Serial/JTAG.
- **The microphones.** The ES7210 setup, and which I2S slot carries them (`MIC_CHANNELS` in
  `firmware/main/config.h`).
- **The speaker.** Volume curve, and whether speech plays smoothly.
- **The connection.** Wi‑Fi joining, the setup portal, mDNS discovery of the hub, and the WebSocket.
- **Calibrations carried over from Puck for Windows.** Turn direction, touch mirroring, and display
  offsets.
- **Never called for real:** the Claude, Spotify, Home Assistant, heating and cloud speech APIs, since
  there were no keys on this machine. They're tested against fakes that check the exact requests.
- **Direct mode on the board:** the TLS connections, streaming Claude over HTTPS, the cloud voice
  through the speaker, and how much internal RAM is left (the Status line from `{"t":"diag"}` shows
  `heap=`).
- **Commands that change real devices.** None were sent, by design: play, volume, power, switching.
- **The Linux desktop app beyond Omarchy.** KDE, GNOME, Sway and X11 desktops are written to their
  documented interfaces and tested against recorded output, but never run there. On any Linux,
  nothing was launched, typed, locked, put to sleep or shut down for real.
- **The Windows tray app since the PC plugins were split.** Their tools moved into a half shared with
  Linux. The Windows half compiles (on Linux) and its logic tests were carried over, but it hasn't
  been run on Windows since.
- **Crashes inside .NET on the development PC are that PC's.** There (an Intel i9-14900 running
  Omarchy), .NET 10 processes now and then die with a segmentation fault: the build tools, test
  runs, and once the hub a few seconds after starting. Every one the kernel logged was on the same
  physical processor core, where gcc has crashed too, and with that core left out
  (`taskset -c 0-7,10-31`) ten test runs in ten were clean, against seven crashes in ten with it.
  A faulty core, not the hub.

The puck reports which chips answered at boot to the hub's log (**Activity** page), and
`{"t":"diag"}` over its COM port prints one line of board state.

## Next steps worth doing

- On-device wake word ("hey puck") and echo cancellation using ESP-SR, now that the firmware is
  ESP-IDF, so you can talk over its answers.
- Timers by voice in direct mode (a small tool the puck runs itself).
- The PC's volume dial and now-playing on the Home face when the PC only shares its tools (sharing
  covers tools today, not dials or media sources).
- Streaming speech-to-text (live transcript on the screen while you talk).
- Over-the-air firmware updates from the hub.

## Credits

- Built on the board work in Puck for Windows.
- [LVGL](https://lvgl.io), [SensorLib and XPowersLib](https://github.com/lewisxhe) (MIT), [ArduinoJson](https://arduinojson.org), and Espressif's es7210/es8311 register sequences (Apache-2.0).
- The [Anthropic C# SDK](https://github.com/anthropics/anthropic-sdk-csharp), [Whisper.net](https://github.com/sandrohanea/whisper.net), [NAudio](https://github.com/naudio/NAudio), and the [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk).
- The [Nunito](https://github.com/googlefonts/nunito) typeface (SIL Open Font License).
- Espressif's [ESP-SR](https://github.com/espressif/esp-sr) echo canceller, fetched at build time
  (its own licence allows use on Espressif chips only).

## Licence

Pucksley is under the [MIT License](LICENSE): use it, change it, build and sell pucks with it;
just keep the copyright notice. The libraries it uses keep their own licences (see Credits).
