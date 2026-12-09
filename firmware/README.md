# Pucksley firmware

ESP-IDF 5.5 project for the Waveshare ESP32-S3-Touch-AMOLED-1.75C (ESP32-S3R8: 8 MB octal PSRAM, 16 MB
flash). See the main README for what it does and docs/PROTOCOL.md for how it talks to the hub.

```powershell
idf.py set-target esp32s3      # once
idf.py build
idf.py -p COM5 flash           # hold BOOT while plugging in if it won't enter download mode
```

`sdkconfig.defaults` only fills in a fresh `sdkconfig`: after it changes, delete `sdkconfig` (it's
generated, not checked in) before building, or the new settings won't take.

After the first USB flash, updates can go over Wi‑Fi through the hub (`hub/ota.cpp`):

```bash
idf.py build && ../scripts/ota.sh [puck name]   # the hub on this machine; PUCKSLEY_HUB for another
```

The image goes to the other app slot (`partitions.csv` has two). New firmware keeps itself once a
hub welcomes it, or after 5 minutes on Wi‑Fi; with no Wi‑Fi in its first 5 minutes, or a crash
before then, it goes back to the one before (`CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE`, a bootloader
setting: that one takes a USB flash). Until it's kept, the puck doesn't deep-sleep.

The native USB port carries the hub protocol (one JSON message per line), so ESP-IDF's own logs go to
UART0 instead. The board layer's own messages are kept and sent to the hub's log once it connects,
and `{"t":"diag"}` sent to the COM port answers with a line of board state, even before the puck is
approved.

| Folder | What |
|---|---|
| `main/hal` | The board: display + LVGL port, touch, motion, buttons, power, deep sleep, audio (ES8311 speaker, ES7210 mics) |
| `main/hub` | Wi-Fi, mDNS, WebSocket (esp_websocket_client), USB Serial/JTAG, setup portal (esp_http_server + captive DNS), NVS, protocol; and direct mode (`direct*.cpp`: Claude and cloud speech over HTTPS when no hub answers) |
| `main/ui` | The faces (LVGL 8.4) |
| `components/sensorlib`, `components/xpowerslib` | Vendored driver libraries (MIT) for touch, motion and the PMU, on the i2c_master driver |
| `tools/sim` | Desktop renderer of the faces (see its README) |
| `tools/test` | Desktop tests for the plain logic (text cleaning, sentences, end of speech, resampling): `./run.sh` |

**Deep sleep** (`main/hal/sleep.cpp`, the policy in `main/ui/ui.cpp`). On battery and unused for
the hub's *Sleep after* (5 min), the puck tells the hub (`sleep`), turns Wi-Fi off, puts the amp,
both codecs, the touch controller and the panel in their own standby, sets the QMI8658 to
wake-on-motion (low-power accelerometer at 21 Hz, INT1 on GPIO21) and deep-sleeps. INT1 or BOOT going
low wakes it; waking is a restart. Before each sleep it checks GPIO21 really follows INT1 (both
levels); if not it stays awake and logs why, so it can't sleep with nothing to wake it.
- A knock wakes it too: start-up reads the motion sensor before anything else, and a puck that lay
  flat and still through that half second goes straight back to sleep, screen and Wi-Fi untouched.
- Woken and then not used (a glance, a nudge), it sleeps again after 40 s rather than 5 min.
- Waking skips the slow parts: it rejoins the same access point on its channel and goes straight to
  the same hub (both kept in RTC memory; mDNS and a full scan if they don't answer), DHCP asks for
  the address it had, and the bootloader doesn't re-check the app image after deep sleep.
- Never on USB power, while a timer runs (the puck can't hear the hub ring it), while the setup
  network is open, or while the assistant is busy.
- `diag` shows `wake=` (what started it), `sleeps=` and `knocks=` (woken by a knock and sent back);
  each real wake logs how long it slept to the hub.

**Things that are one constant each, if the board disagrees:**

| What | Where |
|---|---|
| Which I2S slot carries the mics | `MIC_CHANNELS` in `main/config.h` (0 = left, 1 = right, 2 = both) |
| Mic gain | The puck's settings in the hub (default 30 dB) |
| Speaker loudness curve | `setSpeakerVolume` in `main/hal/audio.cpp` |
| Speech pre-buffer | `SPK_PREBUFFER_MS` in `main/config.h` (default 180 ms) |
| Turn direction | `TURN_SIGN` in `main/config.h`, or *Flip turn direction* in the hub |
| Touch orientation | `TOUCH_MIRROR_X/Y` in `main/config.h` |
| Display offset | `LCD_COL_OFFSET` in `main/config.h` |
| The motion sensor's interrupt pin (wakes it from sleep) | `PIN_IMU_INT` in `main/config.h` |
| How hard a move must be to wake it | `kWakeMg` in `main/hal/motion.cpp` (50 mg between samples) |
| What counts as a knock rather than a hand | `kSettled*` in `main/hal/motion.cpp` |
