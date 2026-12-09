// Firmware updates over Wi-Fi. The hub sends {"t":"ota","url":"/clips/<id>","size":N,"sha":"<SHA-256>"}
// over the WebSocket; a task fetches the image from the hub (the host and port the link uses), writes
// it to the other app slot as it arrives, checks its size and SHA-256 (esp_ota_end checks the image
// itself), and the main loop restarts into it. Progress goes to the hub as {"t":"ota","s":...} and onto
// the screen as a banner.
//
// The new firmware has to prove itself: it keeps itself once a hub welcomes it, or after 5 minutes on
// Wi-Fi with no hub; with no Wi-Fi for its first 5 minutes it goes back to the one before. If it
// crashes before then, the bootloader goes back (CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE). Until it's
// kept it doesn't deep-sleep: waking is a restart, which would count as a failed start.
#include "../platform.h"
#include <ArduinoJson.h>
#include <atomic>
#include <stdio.h>
#include <string.h>
#include <string>
#include "esp_app_desc.h"
#include "esp_heap_caps.h"
#include "esp_http_client.h"
#include "esp_ota_ops.h"
#include "esp_system.h"
#include "mbedtls/sha256.h"
#include "../hal.h"
#include "../hub.h"
#include "../model.h"
#include "internal.h"

namespace hub {
namespace detail {

namespace {

constexpr uint32_t kProveMs = 5 * 60 * 1000;
// The download buffer is in PSRAM: internal RAM is short (~11 KB free with Wi-Fi up), and the flash
// driver copies a PSRAM source through a small internal buffer of its own
constexpr size_t kChunk = 8192;

struct Job {
  char url[224];
  size_t size;
  uint8_t sha[32];
};

// the download task → the main loop
std::atomic<bool> s_busy{false};
std::atomic<int> s_pct{-1};
std::atomic<int> s_result{0};  // 0 running, 1 written (restart), -1 failed
char s_error[96] = "";         // set before s_result = -1

// main loop only
int s_shownPct = -1;
uint32_t s_restartAt = 0;
bool s_pending = false;        // running an image that hasn't proved itself yet
uint32_t s_bootMs = 0;
uint32_t s_wifiSince = 0;
bool s_everWifi = false;

void report(const char* state, int pct = -1, const char* msg = nullptr) {
  JsonDocument d;
  d["t"] = "ota";
  d["s"] = state;
  if (pct >= 0) d["p"] = pct;
  if (msg) d["m"] = msg;
  std::string line;
  serializeJson(d, line);
  sendLine(line.c_str(), TP_WS);
}

void banner(const char* text, NotifyKind kind) {
  MODEL_SET(g_model.notifyText, text);
  g_model.notifyKind = kind;
  g_model.notifyChime = false;
  g_model.notifyAt = millis();
  model_mark(D_NOTIFY);
}

bool hexToBytes(const char* hex, uint8_t* out, size_t n) {
  if (strlen(hex) != n * 2) return false;
  for (size_t i = 0; i < n; i++) {
    unsigned v;
    if (sscanf(hex + 2 * i, "%2x", &v) != 1) return false;
    out[i] = (uint8_t)v;
  }
  return true;
}

// Downloads and writes the image. Returns null when it's in the other slot and set to boot, else why not.
const char* fetch(const Job& job) {
  const esp_partition_t* part = esp_ota_get_next_update_partition(nullptr);
  if (!part) return "no slot to write the update to";
  if (job.size > part->size) return "too big for the app slot";

  esp_http_client_config_t cfg = {};
  cfg.url = job.url;
  cfg.timeout_ms = 15000;
  cfg.buffer_size = 2048;
  cfg.keep_alive_enable = false;
  esp_http_client_handle_t http = esp_http_client_init(&cfg);
  if (!http) {
    hal::logLine("[ota] no memory for the HTTP client: %u internal, %u PSRAM free", (unsigned)heap_caps_get_free_size(MALLOC_CAP_INTERNAL),
                 (unsigned)heap_caps_get_free_size(MALLOC_CAP_SPIRAM));
    return "out of memory for the download";
  }
  uint8_t* buf = (uint8_t*)heap_caps_malloc(kChunk, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  if (!buf) buf = (uint8_t*)malloc(kChunk);
  esp_ota_handle_t ota = 0;
  bool otaOpen = false;
  mbedtls_sha256_context sha;
  mbedtls_sha256_init(&sha);
  const char* err = nullptr;
  size_t got = 0;

  if (!buf) {
    err = "out of memory for the download buffer";
  } else if (esp_http_client_open(http, 0) != ESP_OK) {
    err = "couldn't reach the hub for the download";
  } else if (esp_http_client_fetch_headers(http) < 0 || esp_http_client_get_status_code(http) != 200) {
    err = "the hub didn't have the download (it may have expired)";
  } else if (esp_ota_begin(part, OTA_WITH_SEQUENTIAL_WRITES, &ota) != ESP_OK) {
    err = "couldn't start writing the update";
  } else {
    otaOpen = true;
    mbedtls_sha256_starts(&sha, 0);
    while (got < job.size) {
      int n = esp_http_client_read(http, (char*)buf, kChunk);
      if (n < 0) {
        err = "the download broke off";
        break;
      }
      if (n == 0) break;
      if (got + (size_t)n > job.size) {
        err = "the download is bigger than the hub said";
        break;
      }
      if (esp_ota_write(ota, buf, (size_t)n) != ESP_OK) {
        err = "couldn't write the update to flash";
        break;
      }
      mbedtls_sha256_update(&sha, buf, (size_t)n);
      got += (size_t)n;
      s_pct = (int)(got * 100 / job.size);
    }
    if (!err && got != job.size) err = "the download stopped short";
    uint8_t digest[32];
    if (!err) {
      mbedtls_sha256_finish(&sha, digest);
      if (memcmp(digest, job.sha, sizeof digest) != 0) err = "the download didn't match its SHA-256";
    }
    if (!err) {
      otaOpen = false;
      esp_err_t e = esp_ota_end(ota);
      if (e != ESP_OK) err = e == ESP_ERR_OTA_VALIDATE_FAILED ? "that isn't a valid firmware image" : "couldn't finish writing the update";
      else if (esp_ota_set_boot_partition(part) != ESP_OK) err = "couldn't switch to the new firmware";
    }
  }
  if (otaOpen) esp_ota_abort(ota);
  mbedtls_sha256_free(&sha);
  free(buf);
  esp_http_client_close(http);
  esp_http_client_cleanup(http);
  if (!err) hal::logLine("[ota] wrote %u bytes to %s", (unsigned)got, part->label);
  return err;
}

void otaTask(void* arg) {
  Job* job = static_cast<Job*>(arg);
  const char* err = fetch(*job);
  delete job;
  if (err) {
    snprintf(s_error, sizeof s_error, "%s", err);
    report("failed", -1, err);
    s_result = -1;
  } else {
    report("done");
    s_result = 1;
  }
  vTaskDelete(nullptr);
}

void keep(const char* why) {
  s_pending = false;
  esp_ota_mark_app_valid_cancel_rollback();
  hal::logLine("[ota] keeping this firmware (%s)", why);
}

}  // namespace

void otaBootCheck() {
  esp_ota_img_states_t state;
  const esp_partition_t* running = esp_ota_get_running_partition();
  if (running && esp_ota_get_state_partition(running, &state) == ESP_OK && state == ESP_OTA_IMG_PENDING_VERIFY) {
    s_pending = true;
    s_bootMs = millis();
    hal::logLine("[ota] new firmware in %s: keeping it once a hub welcomes it", running->label);
  }
}

void otaWelcomed() {
  if (s_pending) keep("a hub welcomed it");
}

void otaStart(const char* url, size_t size, const char* shaHex) {
  if (s_busy || s_restartAt) {
    report("failed", -1, "an update is already running");
    return;
  }
  Job* job = new Job();
  job->size = size;
  if (!size || !hexToBytes(shaHex, job->sha, sizeof job->sha)) {
    delete job;
    report("failed", -1, "the update message is missing its size or SHA-256");
    return;
  }
  char host[64];
  uint16_t port = 0;
  if (!strncmp(url, "http://", 7)) {
    snprintf(job->url, sizeof job->url, "%s", url);
  } else if (url[0] == '/' && hubAddress(host, sizeof host, &port)) {
    snprintf(job->url, sizeof job->url, "http://%s:%u%s", host, (unsigned)port, url);
  } else {
    delete job;
    report("failed", -1, "no address to download the update from");
    return;
  }
  s_busy = true;
  s_result = 0;
  s_pct = 0;
  s_shownPct = -1;
  if (xTaskCreatePinnedToCore(otaTask, "ota", 6144, job, 3, nullptr, 0) != pdPASS) {
    delete job;
    s_busy = false;
    hal::logLine("[ota] no memory for the task: %u internal free", (unsigned)heap_caps_get_free_size(MALLOC_CAP_INTERNAL));
    report("failed", -1, "out of memory for the update task");
    return;
  }
  hal::logLine("[ota] downloading %u bytes", (unsigned)size);
  report("start");
  banner("Updating the puck...", NotifyKind::Info);
}

void otaTick(uint32_t now) {
  if (s_busy) {
    int result = s_result;
    if (result == 1) {
      s_busy = false;
      banner("Updated. Restarting...", NotifyKind::Info);
      s_restartAt = (now + 1500) | 1;  // the "done" and the banner get out first
    } else if (result == -1) {
      s_busy = false;
      char text[128];
      snprintf(text, sizeof text, "Update failed: %s", s_error);
      banner(text, NotifyKind::Alert);
      hal::logLine("[ota] failed: %s", s_error);
    } else {
      // the banner shows for ~4 s: keep it up, with the progress every 10%
      int pct = s_pct;
      if (pct / 10 != s_shownPct / 10 || (int32_t)(now - g_model.notifyAt) > 3000) {
        s_shownPct = pct;
        char text[64];
        snprintf(text, sizeof text, "Updating the puck... %d%%", pct);
        banner(text, NotifyKind::Info);
        report("progress", pct);
      }
    }
  }
  if (s_restartAt && (int32_t)(now - s_restartAt) >= 0) {
    storeFlush();
    esp_restart();
  }

  if (!s_pending) return;
  const bool onWifi = g_model.net >= NetState::Searching && g_model.net != NetState::Portal;
  if (onWifi) {
    s_everWifi = true;
    if (!s_wifiSince) s_wifiSince = now | 1;
    if (now - s_wifiSince >= kProveMs) keep("5 minutes on Wi-Fi");
  } else {
    s_wifiSince = 0;
    if (!s_everWifi && now - s_bootMs >= kProveMs) {
      hal::logLine("[ota] no Wi-Fi in 5 minutes: going back to the firmware before");
      delay(200);
      esp_ota_mark_app_invalid_rollback_and_reboot();
    }
  }
}

bool otaHoldsSleep() { return s_busy || s_restartAt || s_pending; }

// "abcd1234": the start of this build's ELF SHA-256, so the hub can tell builds apart
const char* buildId() {
  static char id[9] = "";
  if (!id[0]) esp_app_get_elf_sha256(id, sizeof id);
  return id;
}

}  // namespace detail

bool updating() { return detail::otaHoldsSleep(); }

}  // namespace hub
