// Deep sleep. On battery, after a while unused (the policy is ui.cpp's), everything but the motion
// sensor goes off and the chip stops: the board then draws tens of µA instead of ~100 mA awake on
// Wi-Fi. Picking the puck up (the sensor's wake-on-motion line on GPIO21) or pressing BOOT wakes
// it, and waking is a restart: the screen is up in well under a second and the hub a second or so
// later.
//
// A knock on the desk wakes it too. Start-up reads the motion sensor before anything else (the gyro
// bias seed, ~0.4-0.9 s after the motion that woke it): if the puck lay flat and still all through
// it, nobody has it, and it goes straight back to sleep before the screen or Wi-Fi are touched.
#include "../platform.h"
#include <stdio.h>
#include <sys/time.h>
#include <driver/gpio.h>
#include <driver/rtc_io.h>
#include <esp_attr.h>
#include <esp_sleep.h>
#include <esp_system.h>
#include "../config.h"
#include "hal_internal.h"

namespace hal {
namespace detail {

namespace {

// Kept through deep sleep in RTC memory (cleared at power-on)
RTC_DATA_ATTR uint32_t s_sleeps = 0;          // times it went to sleep since power-on
RTC_DATA_ATTR uint32_t s_knocks = 0;          // woken by a knock and sent straight back, since power-on
RTC_DATA_ATTR uint32_t s_knocksThisNap = 0;   // the same, since it last went to sleep from use
RTC_DATA_ATTR int64_t s_asleepSinceUs = 0;    // system time it went to sleep (the RTC keeps it counting)

WakeReason s_reason = WakeReason::PowerOn;

// Pins that must not change while it sleeps: the amp stays off, the panel's and the touch
// controller's resets stay high (a reset would start either at full power), the panel deselected.
struct HeldPin {
  int pin;
  int level;
};
constexpr HeldPin kHeld[] = {{PIN_PA_EN, 0}, {PIN_LCD_RST, 1}, {PIN_TP_RST, 1}, {PIN_LCD_CS, 1}};

int64_t nowUs() {
  struct timeval tv;
  gettimeofday(&tv, nullptr);
  return (int64_t)tv.tv_sec * 1000000 + tv.tv_usec;
}

const char* reasonName(WakeReason r) {
  switch (r) {
    case WakeReason::PowerOn: return "start";
    case WakeReason::Motion: return "motion";
    case WakeReason::Button: return "button";
    case WakeReason::Other: return "other";
  }
  return "?";
}

// The motion sensor must already be armed (motionArmWake)
[[noreturn]] void sleepNow() {
  for (const HeldPin& h : kHeld) {
    const gpio_num_t pin = (gpio_num_t)h.pin;
    // The level first, then the pad takes it as hold is released and set again: no glitch, whether
    // it's held from the last sleep (a knock) or still driven by its driver
    gpio_set_level(pin, h.level);
    gpio_set_direction(pin, GPIO_MODE_OUTPUT);
    gpio_hold_dis(pin);
    gpio_hold_en(pin);
  }
  gpio_deep_sleep_hold_en();  // the digital pads held too (the amp's, 46); the rest are isolated

  // Either line going low wakes it: the motion sensor's INT1 (idle high, toggled by a move) or BOOT.
  // RTC pull-ups keep both high when nothing drives them; those need the RTC peripherals powered.
  esp_sleep_pd_config(ESP_PD_DOMAIN_RTC_PERIPH, ESP_PD_OPTION_ON);
  const int wakePins[] = {PIN_IMU_INT, PIN_BOOT_BTN};
  for (int pin : wakePins) {
    rtc_gpio_pullup_en((gpio_num_t)pin);
    rtc_gpio_pulldown_dis((gpio_num_t)pin);
  }
  esp_sleep_enable_ext1_wakeup_io((1ULL << PIN_IMU_INT) | (1ULL << PIN_BOOT_BTN), ESP_EXT1_WAKEUP_ANY_LOW);

  s_sleeps++;
  esp_deep_sleep_start();
}

}  // namespace

void sleepBootBegin() {
  s_reason = WakeReason::PowerOn;
  if (esp_reset_reason() != ESP_RST_DEEPSLEEP) return;
  s_reason = WakeReason::Other;
  if (esp_sleep_get_wakeup_cause() == ESP_SLEEP_WAKEUP_EXT1) {
    const uint64_t pins = esp_sleep_get_ext1_wakeup_status();
    // A press is deliberate: it wins over the motion that came with it
    if (pins & (1ULL << PIN_BOOT_BTN)) s_reason = WakeReason::Button;
    else if (pins & (1ULL << PIN_IMU_INT)) s_reason = WakeReason::Motion;
  }
}

void sleepIfKnocked() {
  if (s_reason != WakeReason::Motion || !motionSettled()) return;
  if (powerVbusNow()) return;  // plugged in (that's what moved it): stay up on the charger
  if (!motionArmWake()) return;  // can't: stay awake, as before it slept
  s_knocks++;
  s_knocksThisNap++;
  sleepNow();
}

void sleepReleasePins() {
  for (const HeldPin& h : kHeld) gpio_hold_dis((gpio_num_t)h.pin);
  gpio_deep_sleep_hold_dis();
  if (s_reason == WakeReason::PowerOn || !s_asleepSinceUs) return;
  // For the hub's log (sent once it connects): how long it slept, and what woke it
  const int64_t sleptS = (nowUs() - s_asleepSinceUs) / 1000000;
  char slept[24];
  if (sleptS >= 3600) snprintf(slept, sizeof slept, "%lldh %02lldm", sleptS / 3600, sleptS / 60 % 60);
  else snprintf(slept, sizeof slept, "%lldm %02llds", sleptS / 60, sleptS % 60);
  char seed[64];
  motionSettledDiag(seed, sizeof seed);
  hal::logLine("[sleep] woke (%s) after %s asleep, %lu knock%s ignored meanwhile (%s)", reasonName(s_reason), slept,
               (unsigned long)s_knocksThisNap, s_knocksThisNap == 1 ? "" : "s", seed);
}

int sleepDiag(char* buf, size_t len) {
  return snprintf(buf, len, "wake=%s sleeps=%lu knocks=%lu ", reasonName(s_reason), (unsigned long)s_sleeps,
                  (unsigned long)s_knocks);
}

}  // namespace detail

WakeReason wakeReason() { return detail::s_reason; }

bool armWakeOnMotion() {
  detail::inputPause(true);
  if (detail::motionArmWake()) return true;
  detail::inputPause(false);
  return false;
}

void deepSleep() {
  detail::audioSuspend();                // the amp off, both codecs in standby
  if (displayOn()) setDisplayOn(false);  // the panel: display off, sleep in
  detail::touchSleep();
  detail::s_knocksThisNap = 0;
  detail::s_asleepSinceUs = detail::nowUs();
  detail::sleepNow();
}

}  // namespace hal
