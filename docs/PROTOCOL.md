# Pucksley link protocol (v1)

The puck (ESP32-S3 firmware) talks to the **Pucksley Hub** (the .NET server that runs Claude, speech
and the plugins). The puck is a voice terminal: it streams its microphone to the hub, plays the
hub's speech on its own speaker, and draws what the hub tells it to. It never needs a PC: the hub
can run on any always-on machine on the LAN (a PC, a NAS in Docker, a Raspberry Pi).

## Transports

Both transports carry the same JSON messages. Every message is a JSON object with a short type key
`"t"`. Unknown types and unknown fields **must be ignored** by both sides.

### Wi-Fi: WebSocket (primary)

- The puck connects to `ws://<hub>:<port>/puck` (default port **8765**).
- **Text frames** carry one JSON message each.
- **Binary frames** carry audio: raw PCM, signed 16-bit little-endian, mono, **16 000 Hz**.
  - puck → hub binary = microphone audio (only while listening)
  - hub → puck binary = speech to play (only between `spk start` and `spk end`)
  - hub → puck binary starting `PVF1` = a talking-face video frame (see [Talking face](#talking-face)); only to
    pucks whose `hello` lists the `video` capability
  - Frames are any whole number of samples; the puck sends 20 ms (640 bytes), the hub sends 20–60 ms.
- Finding the hub: the puck browses mDNS for `_pucksley._tcp` (TXT `path=/puck`, `id=<hub id>`, `v=1`),
  unless a hub URL was set in its Wi-Fi setup page or sent with `hubaddr`.
  - The puck connects to the first IPv4 address in the answer. So the hub answers on each network
    it's on with only the address it has there (a machine with Docker, a virtual machine or a VPN
    has addresses a puck can't reach), and keeps that right as its addresses change.

### USB serial (setup, and a fallback transport)

- ESP32-S3 native USB CDC (VID `0x303A`, PID `0x1001`). DTR/RTS **off** (they can reset the chip).
- NDJSON: one JSON message per line, `\n` terminated, max **1024 bytes** per line. Lines that don't
  start with `{` are boot logs and are ignored.
- Audio travels base64-encoded: `{"t":"au","d":"<base64 PCM>"}` (≤ 640 PCM bytes per line), in both
  directions, with the same meaning as WebSocket binary frames.
- The hub opens the port and sends `hello` (every 2 s until answered); the puck answers with its own
  `hello`. A puck connected over USB is trusted without approval (someone has it in their hands).

When both transports are up, the hub prefers Wi-Fi for audio and keeps USB for setup.

## Handshake and approval

1. Puck → hub:
   ```json
   {"t":"hello","v":1,"fw":"1.0.0","id":"a1b2c3d4e5f60708","name":"Puck-1D4D","token":"<token or empty>",
    "bat":87,"chg":false,"usb":true,"ip":"192.168.1.50","rssi":-55,"ssid":"Home","face":"assistant","caps":["mic","spk","video"]}
   ```
   `id` is derived from the chip's MAC and never changes. `token` is what this hub gave the puck
   last time (empty on first contact). Firmware from December 2026 adds `build` (the build's
   `git describe`) and `elf` (the start of its ELF SHA-256, which tells two builds of one commit apart).
2. Hub → puck, one of:
   - `{"t":"welcome","ok":true,"hub":"MY-PC","hubId":"9f3c…","name":"Kitchen","token":"<token>"}` —
     accepted. The puck stores `token` (and `hubId`) in flash. `name` is the puck's friendly name.
   - `{"t":"welcome","ok":false,"pending":true,"code":"482"}` — the hub doesn't know this puck. The
     puck shows the code; someone approves it in the hub's web page (which shows the same code).
     When they do, the hub sends `welcome ok:true` with a fresh token on the same connection.
   - `{"t":"welcome","ok":false,"error":"Rejected"}` — the puck shows the error and retries in 30 s.
3. After `welcome ok:true` the hub sends `time`, `cfg`, `ctls`, `wdgs` and `state`.

Until welcomed, the hub ignores everything from the puck except `hello`, `pong`, `bat`, `log`,
`net` and `diag`.

## Keepalive

Hub → puck `{"t":"ping"}` every 5 s; puck → hub `{"t":"pong"}`. Either side drops the link after
15 s of silence. The puck reconnects with backoff (1 s, 2 s, 5 s, then every 10 s).

## Voice

```
puck  {"t":"talk","a":"start","via":"tap"}        person tapped (or lifted the puck: "via":"lift")
hub   {"t":"ai","s":"listening"}
puck  <binary mic frames …>
puck  {"t":"talk","a":"stop"}                      tapped again (or put down) — or the hub hears the end itself
hub   {"t":"ai","s":"thinking"}                    puck stops sending audio on any state but listening
hub   {"t":"heard","text":"turn the kitchen down a bit"}
hub   {"t":"act","icon":"music","text":"Kitchen 30%","s":"ok"}
hub   {"t":"reply","text":"Done — the kitchen is at 30.","done":false}
hub   {"t":"spk","a":"start","id":7}
hub   <binary speech frames …>
hub   {"t":"spk","a":"end","id":7}
hub   {"t":"reply","text":"Done — the kitchen is at 30.","done":true}
puck  {"t":"spk","s":"done","id":7}                the puck finished playing it
hub   {"t":"ai","s":"idle"}                         (or {"t":"listen"} for a follow-up question)
```

| Message | Dir | Fields | Meaning |
|---|---|---|---|
| `talk` | P→H | `a`: `start`/`stop`/`cancel`; `via`: `tap`/`lift`/`hub`/`voice` | Start listening (mic frames follow), end of the utterance, or throw it away. `start` while the hub is speaking interrupts it. `voice`: the person talked over the puck while it spoke (the mic frames start with the half second before it noticed). After `hub` or `voice`, nothing clear said ends quietly (no "didn't catch that"). |
| `ai` | H→P | `s`: `idle`/`listening`/`thinking`/`speaking`/`error`; `text` (error message) | The assistant's state. The puck stops streaming the mic on anything but `listening`. |
| `heard` | H→P | `text` (≤ 300), `partial` bool | What the person said (the transcript). `partial`: the words so far, while they're still talking (live recognition); the puck shows them as it listens. |
| `reply` | H→P | `text` (≤ 700, the whole reply so far), `done` bool | The answer as it is written. |
| `act` | H→P | `icon`, `text` (≤ 60), `s`: `run`/`ok`/`err` | A tool is running / ran ("Kitchen 30%"). Icons: `music` `volume` `heat` `light` `tv` `plug` `search` `timer` `pc` `home` `note` `weather` `tool`. |
| `spk` | H→P | `a`: `start`/`end`/`stop`; `id` | Speech audio follows / no more audio for `id` (play out what's buffered) / stop now and flush. |
| `spk` | P→H | `s`: `done`; `id` | The puck finished playing utterance `id` (or it was stopped). |
| `listen` | H→P | | Start listening as if tapped: after an answer, for the person's reply (unless they said thanks or that was all). The puck replies with `talk start` `via:"hub"`. |

## Talking face

When a face plugin (Openspline) is ready and the puck is on Wi-Fi with the `video` capability, a reply's
speech goes through the face service, and the hub streams frames along with the audio:

```
hub   {"t":"spk","a":"start","id":8}
hub   <binary "PVF1" + pts + JPEG>                 a frame, then its 40 ms of audio, and so on
hub   <binary speech frames …>
hub   {"t":"spk","a":"end","id":8}
hub   {"t":"fv","a":"end"}                          no more frames: the puck plays out what it has
```

- **Frame message** (binary): `PVF1`, then `pts` as u32 little-endian, then a baseline JPEG. `pts` is the position
  in utterance `id`'s audio, in samples, where the frame belongs: the puck shows it when its speaker gets there and
  skips frames it's too late for. The hub sends 464 × 464 (quality 70, the background black, cut to the circle);
  the puck takes any size that's a multiple of 8, at least 464, and shows the centre 464 × 464.
- The puck takes the whole screen for the frames and gives it back after `fv end` once the audio has played out,
  after 1.5 s without frames or audio, or on `spk stop`. A tap or the button during it sends `talk cancel`.
- No `video` capability, USB only, or the face service sending nothing within 6 s: the reply plays as plain audio.

## Puck state and settings

| Message | Dir | Fields | Meaning |
|---|---|---|---|
| `time` | H→P | `epoch` (unix s, UTC), `tz` (minutes east of UTC), `tzp` (the zone as a POSIX TZ rule, e.g. `NZST-12NZDT,M9.5.0,M4.1.0/3`) | After welcome and every 10 min. The puck sets its own clock and zone from it, so it keeps local time (daylight saving included) with no hub. |
| `cfg` | H→P | any of `bright` 10–100, `sound` bool, `dim` s, `off` s (0 = never), `sleep` s (on battery, unused this long: deep sleep until picked up; 0 = never), `sens` 0.25–4, `flip` bool, `spk` 0–100 speaker volume, `mic` 0–37 mic gain dB, `lift` bool (lift to talk), `barge` bool (talking over the puck while it speaks interrupts it), `name` str | Device settings. Partial updates allowed. |
| `state` | H→P | any of `title`, `artist`, `src` (room/app), `play` bool, `vol` 0–100, `mute` bool | Now playing, for the home face. Partial updates allowed. |
| `notify` | H→P | `text` (≤ 120), `kind`: `info`/`ai`/`alert`, `chime` bool | A banner for ~4 s (timer done, reminder, …). |
| `face` | H→P | `f` face id | Show a face. |
| `face` | P→H | `f` | The face now showing. |
| `bat` | P→H | `p` 0–100 (-1 = none), `chg`, `usb`, `mv` | On change and every 60 s. |
| `net` | P→H | `ip`, `rssi`, `ssid` | After joining Wi-Fi and every 60 s. |
| `spkvol` | P→H | `v` 0–100 | The puck's own speaker volume was changed on the puck (throttled). |
| `sleep` | P→H | | The puck is going to deep sleep (on battery, unused for `cfg.sleep`): it closes the link and turns Wi-Fi off until it's picked up, then reconnects as usual. The hub closes the link at once and shows the puck as asleep rather than offline. |
| `log` | P→H | `m` | Debug text for the hub's log. |
| `diag` | both | `m` (P→H) | `{"t":"diag"}` asks the puck for one line of board state. |

## Controls (dials the plugins put on the puck)

The hub sends the list of controls; the puck's **Controls** face shows one at a time with a big
dial. The control marked `main` is also what turning the **Home** face changes.

```
hub   {"t":"ctls","n":3}                                     the list is replaced; n items follow
hub   {"t":"ctl","i":0,"id":"sonos.kitchen.vol","g":"Sonos","n":"Kitchen","k":"num","v":25,"min":0,"max":100,"step":1,"u":"%","main":true}
hub   {"t":"ctl","i":1,"id":"ufh.setpoint","g":"Heating","n":"House","k":"num","v":21,"min":10,"max":28,"step":0.5,"u":"°C"}
hub   {"t":"ctl","i":2,"id":"plug.lamp","g":"Plugs","n":"Lamp","k":"bool","on":true}
hub   {"t":"ctlv","id":"sonos.kitchen.vol","v":26}           one control's value changed (partial)
puck  {"t":"ctl","id":"sonos.kitchen.vol","v":27}           the person turned it (throttled ~8 Hz, last value always sent)
puck  {"t":"ctl","id":"plug.lamp","on":false}               toggled
puck  {"t":"ctl","id":"tv.off","a":"press"}                  pressed an action
puck  {"t":"media","a":"toggle"}                             home face: tap = play/pause, swipe = "next"/"prev"
puck  {"t":"media","a":"vol","v":32}                         home face: turned (throttled); "mute" toggles mute
```

Control kinds (`k`): `num` (a value with `min`/`max`/`step`/`u` unit), `bool` (`on`), `act` (a button),
`sel` (`opts` array of strings, `v` = index). `txt` overrides the displayed value. At most 16 controls.

## Widgets (cards the plugins put on the puck)

The **Widgets** face shows one card per page: a reading at a glance with a few states under it,
and optionally a gauge around the rim and a dial. A person swipes between cards.

```
hub   {"t":"wdgs","n":2}                                      the list is replaced; n cards follow
hub   {"t":"wdg","i":0,"id":"w0","g":"Pool","v":"22.9","u":"°C","cap":"pH 7.4 · ORP 715",
       "rows":[["Pool pump","75%",2],["Spa pump","On",2],["Spa heating","On",3],["Acid dosing","Off",1]]}
hub   {"t":"wdg","i":1,"id":"w1","g":"Spa","v":"38.7","u":"°C","cap":"Set","gauge":[30,40,38.7,39.5],"ctl":"c4",
       "rows":[["Heating","Off",1],["Spa pump","Off",1],["Power","Peak to 21:00",0]]}
hub   {"t":"wdg","i":0, …}                                     one card changed: card i is replaced whole
puck  {"t":"ctl","id":"c4","v":38.5}                           turned on a card with a dial: the control changes
```

| Field | Meaning |
|---|---|
| `g` | The title (≤ 20). |
| `v`, `u` | The reading (≤ 10; none shows a dash) and its unit. |
| `cap` | The line under the reading (≤ 30). With `ctl` it labels the dial's value, which the puck adds and keeps current: `"Set"` shows *Set 39.5°C*. |
| `rows` | Up to 4 `[label, value, tone]`. Tones: `0` none (no dot), `1` off (grey dot, grey value), `2` on (green), `3` warm (orange), `4` alert (red dot, red value). |
| `gauge` | `[min, max, value]` or `[min, max, value, mark]`: an arc around the rim up to `value`, and a mark (a target). With `ctl` the dial's value is the mark. |
| `ctl` | The short id of a `num` control. Turning the puck on the card changes that control, sent as `ctl` exactly as from the Controls face; while it turns, the card shows the new value. |

The hub sends the list after the controls (a card names its dial by the control's short id), the
whole list again whenever the controls change, and otherwise only the cards that changed. At most 8
cards. The face is in the picker only while there are some.

## Timers and confirmations

| Message | Dir | Fields | Meaning |
|---|---|---|---|
| `timer` | H→P | `id`, `sec` (remaining), `label`; or `id` + `cancel:true` | A timer the hub is running (the hub is the source of truth; the puck counts down for display). When it ends the hub sends `notify` with `chime:true`. |
| `timer` | P→H | `a`: `start`, `sec`, `label`; or `a`: `cancel`, `id` | Set or cancel a timer from the puck's Timer face. |
| `confirm` | H→P | `id`, `text` (≤ 160) | Ask before doing something drastic ("Shut down MY-PC?"). The puck shows Yes/No: turn clockwise for Yes, anticlockwise for No, then tap. |
| `ans` | P→H | `id`, `ok` bool | The answer. |
| `confirm_end` | H→P | `id` | Answered elsewhere or timed out. |

## Firmware updates (over Wi-Fi)

```
hub   {"t":"ota","url":"/clips/3f2a…","size":2172384,"sha":"9c1e…"}     new firmware: fetch it from the hub
puck  {"t":"ota","s":"start"}
puck  {"t":"ota","s":"progress","p":40}                                  every 10%
puck  {"t":"ota","s":"done"}                                              written and checked: restarting into it
puck  {"t":"ota","s":"failed","m":"the download didn't match its SHA-256"}
```

- `url` is a path on the hub, which the puck fetches (plain HTTP GET) from the host and port its
  WebSocket uses; a full `http://` URL works too. The hub serves it as a clip (an unguessable id that
  lasts 15 minutes). `sha` is the image's SHA-256 in hex; the puck checks it and the size before it
  switches to the new image.
- After `done` the puck restarts and says `hello` with the new `build` and `elf`. The new firmware
  keeps itself once a hub welcomes it, or after 5 minutes on Wi-Fi; with no Wi-Fi in its first 5
  minutes, or a crash before then, the puck goes back to the firmware before.
- Wi-Fi only (USB lines are too short for it). The hub's `POST /api/pucks/{id}/firmware` (the image
  as the body) starts it, checks the image is an ESP32-S3 build of this project first, and answers
  once the puck is running it.

## Wi-Fi and hub setup

| Message | Dir | Fields | Meaning |
|---|---|---|---|
| `wifi` | H→P | `ssid`, `pass` | Save Wi-Fi credentials and (re)connect. Normally sent over USB. |
| `wifi` | P→H | `s`: `saved`/`connecting`/`connected`/`failed` | Progress. |
| `hubaddr` | H→P | `url` (`ws://host:port/puck`, empty = find by mDNS) | Where to find the hub. |
| `forget` | H→P | | Forget this hub's token (unpair). The puck also wipes its direct mode setup. |
| `setup` | H→P | | Open the puck's Wi-Fi setup access point. |

Without Wi-Fi credentials (or when asked from the Status face) the puck opens an access point
`Puck-XXXX` with a setup page at `http://192.168.4.1/`: pick the network, type the password,
optionally the hub address.

## Direct mode (talking to Claude without the hub)

When a puck is on Wi-Fi but can't reach a hub (it's off, or the network between them is down), it
asks Claude itself: it records with its own end-of-speech detection, sends the recording to a
cloud speech-to-text service, streams Claude's answer (Messages API, with web search) and speaks it
through a cloud voice, sentence by sentence. Questions and conversation only: home control, music,
timers by voice and the PC need the hub. Timers set on the puck's Timer face work either way (with
no hub the puck keeps and rings them itself).

The hub gives each puck what it needs after the welcome, **over Wi-Fi only** (the messages are
longer than USB's line limit, and direct mode needs Wi-Fi anyway), and again whenever it changes.
The puck saves them in flash and uses them only while no hub answers:

| Message | Fields | Meaning |
|---|---|---|
| `direct` `a:"claude"` | `key`, `model`, `effort`, `max` (tokens), `search` bool, `loc` (web search `user_location`), `keep` (minutes a conversation lasts), `follow` bool (listen again after a question), `sys` (system prompt) | Claude. The puck adds the time and "the hub isn't reachable" to each request. |
| `direct` `a:"stt"` | `name`, `url`, `fmt`: `multipart` or `wav`, `hdr` (["Name: value", …]), `fields` ([[name, value], …]), `file` (the form field for the WAV), `text` (where the transcript is in the JSON answer: a field name, or a dotted path where numbers index arrays, e.g. `results.channels.0.alternatives.0.transcript`) | How to transcribe: POST the recording (16 kHz mono WAV) as multipart form data, or as the whole body. |
| `direct` `a:"tts"` | `name`, `url`, `hdr`, `body` (with `%TEXT%` where the sentence goes), `esc`: `json` (the sentence as a JSON string literal) or `xml`, `rate` (Hz of the raw 16-bit PCM that comes back); or `off:true` | How to speak a sentence. Without it the answer only shows on the screen. |
| `direct` `a:"listen"` | `end` (ms of silence that ends a question), `nospeech` (s), `max` (s), `sens` | End-of-speech detection, as the hub's Voice settings. |
| `direct` `a:"off"` | | Direct mode is off (or the hub lost its key): wipe the saved setup. |

The requests come from the speech plugins (`IDirectSpeechToText`, `IDirectTextToSpeech` in the
SDK): Deepgram, OpenAI (or an OpenAI-compatible cloud server such as Groq), ElevenLabs and Azure
can be called from the puck; local Whisper and Piper can't (they only run on the hub). The puck reads
an answer up to 16 levels deep (10 up to firmware 1.2.1, so the hub asks Deepgram for punctuation
rather than smart formatting, whose paragraphs sit at level 11). The keys travel in
the clear on the local network (like everything else on the `ws://` link) and sit in the puck's
flash: use keys you can revoke, ideally with spending limits.

## Face ids

`assistant`, `home`, `controls`, `widgets`, `timer`, `status`, `confirm`, `setup`, `picker`, `spin`, `dice`, `pong`.
