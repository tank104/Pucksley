// The picker: the side button brings it up over any face. Turn through the faces (one every 24°,
// stopping at the ends), run a finger round the rim like a dial, or drag one across; tap or press
// the button to open one, hold to back out.
//
// Held in the hand it can't be spun on its own axis, so there it goes by the twist of the wrist
// instead (hal::heldDial: which way down is on the screen): twist it and back for one face, keep it
// twisted to carry on. A thumb gets some slack too: a short flick moves one face, and a press
// that slid a little or lasted a little long still opens.
#include <math.h>
#include "ui_common.h"

namespace ui {
namespace picker {

static constexpr float STEP_DEG = 24.0f;
static constexpr int STEP_PX = 70;  // a finger dragged this far moves one face

// A finger going round the rim turns the choice like the dial (clockwise: the next face); one
// dragged across goes the way it goes (left or up: the next). Which it is gets settled once the
// finger has moved a little, and kept until it lifts: a circle changes direction all the way
// round, so reading each move as a straight line sent the choice back half way round.
static constexpr int DECIDE_PX = 16;            // moved this far: settle which it is
static constexpr float WHEEL_MIN_R = 90.0f;     // round the rim: it started at least this far out...
static constexpr float WHEEL_TANGENT = 0.6f;    // ...moving mostly round the middle, not toward it (sine of the angle)
static constexpr float WHEEL_STEP_DEG = 40.0f;  // this far round: one face
static constexpr float WHEEL_FLICK_DEG = 10.0f; // a quick flick round, too short for a step: still one

// Held: a joystick, not a dial (a wrist only twists so far, and there are eight faces)
static constexpr float TWIST_STEP_DEG = 16.0f;  // twisted this far from where it rests: one face
static constexpr float TWIST_REST_DEG = 7.0f;   // back within this: ready for the next
static constexpr uint32_t TWIST_REPEAT_FIRST_MS = 550;  // kept twisted: on to the next after this...
static constexpr uint32_t TWIST_REPEAT_MS = 300;        // ...and then every this
static constexpr uint32_t TWIST_SETTLE_MS = 250;        // picked up, or a finger just left the glass: where it rests then is the middle

// A thumb on a held puck: a press that slid up to this far, and lasted up to this long (counted to
// when the lift is noticed, ~250 ms late), still opens. A Tap needs under 14 px and 450 ms.
static constexpr int LOOSE_TAP_PX = 30;
static constexpr uint32_t LOOSE_TAP_MS = 700;
static constexpr uint32_t LOOSE_TAP_WAIT_MS = 40;  // a real Tap follows the TouchUp at once: let it win

static lv_obj_t* s_box;
static lv_obj_t* s_dots;
static lv_obj_t* s_glyph;
static lv_obj_t* s_name;
static lv_obj_t* s_hint;
static FaceId s_items[F_COUNT];
static int s_n = 0;
static int s_sel = 0;
static bool s_open = false;
static uint32_t s_lastInput = 0;
static Detents s_det;
static int16_t s_dragX = 0, s_dragY = 0;  // where the finger was when it last moved the choice

// the finger now on the glass
static bool s_touching = false;
static bool s_touchStepped = false;       // it moved the choice (a drag): lifting it doesn't open
static int16_t s_downX = 0, s_downY = 0;
static int s_touchFar2 = 0;               // furthest it got from where it went down (px²)
static uint32_t s_downAt = 0;
static uint32_t s_looseTapAt = 0;         // a press that wasn't quite a Tap ended here (0 = none)
enum class Drag : uint8_t { Undecided, Line, Wheel };
static Drag s_drag = Drag::Undecided;
static float s_wheelAng = 0;              // where the finger is round the middle (degrees, clockwise from 12)
static float s_wheelAcc = 0;              // turned since the last step

// twisting it, held
static bool s_twistOn = false;            // have a resting angle
static float s_twistRest = 0;
static int s_twistDir = 0;                // twisted past a step that way (0 = back at rest)
static uint32_t s_twistAt = 0;            // when it last stepped
static int s_twistRepeats = 0;
static uint32_t s_twistSettleAt = 0;
static bool s_hintHeld = false;

// glyph parts that need to outlive the call that drew them
static Spark s_spark;
static lv_point_t s_needlePts[2];

void create() {
  s_box = box(lv_layer_top(), LCD_W, LCD_H, COL_BG, 0);
  lv_obj_set_pos(s_box, 0, 0);
  s_dots = plain(s_box);
  lv_obj_set_size(s_dots, LCD_W, LCD_H);
  s_glyph = plain(s_box);
  lv_obj_set_size(s_glyph, 180, 180);
  at(s_glyph, CX, CY - 26);
  s_name = label(s_box, &nunito_40, COL_WHITE, "");
  at(s_name, CX, 326);
  s_hint = hintLabel(s_box, "Turn or swipe \xC2\xB7 Tap: open", 380);
  s_hintHeld = false;
  hide(s_box, true);
}

bool isOpen() { return s_open; }

static void buildList() {
  s_n = 0;
  s_items[s_n++] = F_ASSISTANT;
  s_items[s_n++] = F_HOME;
  if (g_model.ctlCount > 0) s_items[s_n++] = F_CONTROLS;
  if (g_model.wdgCount > 0) s_items[s_n++] = F_WIDGETS;
  s_items[s_n++] = F_TIMER;
  s_items[s_n++] = F_STATUS;
  s_items[s_n++] = F_SPIN;
  s_items[s_n++] = F_DICE;
  s_items[s_n++] = F_PONG;
}

static void render(int dir) {
  lv_obj_clean(s_dots);
  const float spacing = 10.0f;
  float start = -spacing * (s_n - 1) / 2.0f;
  for (int i = 0; i < s_n; i++) {
    bool on = i == s_sel;
    lv_obj_t* d = circle(s_dots, on ? 14 : 8, on ? COL_YELLOW : COL_GREY2);
    float x, y;
    polar(start + i * spacing, 204, &x, &y);
    at(d, (int)x, (int)y);
  }
  lv_obj_clean(s_glyph);
  drawGlyph(s_items[s_sel], s_glyph);
  setText(s_name, face(s_items[s_sel]).name);
  if (dir) {
    lv_obj_set_style_translate_x(s_glyph, 0, 0);
    rise(s_glyph, dir > 0 ? 10 : -10, 180);
  }
}

void open() {
  if (s_open) return;
  buildList();
  s_sel = 0;
  for (int i = 0; i < s_n; i++)
    if (s_items[i] == current()) s_sel = i;
  s_det.reset();
  s_open = true;
  s_lastInput = lv_tick_get();
  s_touching = false;
  s_looseTapAt = 0;
  s_twistOn = false;
  s_twistSettleAt = s_lastInput + TWIST_SETTLE_MS;
  hal::setInputMode(InputMode::Ui);
  render(0);
  fadeIn(s_box, 150);
  hal::beep(Tone::Tap);
}

void close() {
  if (!s_open) return;
  s_open = false;
  fadeOut(s_box, 140);
  restoreInputMode();
}

// Moves the choice by n, stopping at the ends; false if it was already there
static bool step(int n) {
  int sel = s_sel + n;
  if (sel < 0) sel = 0;
  if (sel > s_n - 1) sel = s_n - 1;
  if (sel == s_sel) return false;
  s_sel = sel;
  hal::beep(Tone::Tick);
  render(n);
  return true;
}

static void choose() {
  FaceId f = s_items[s_sel];
  hal::beep(Tone::Select);
  s_open = false;
  s_looseTapAt = 0;
  fadeOut(s_box, 140);
  pickerChose(f);
}

// Clockwise degrees from 12 o'clock, round the middle of the screen
static float rimAngle(int x, int y) { return atan2f((float)(x - CX), (float)(CY - y)) * 180.0f / PI_F; }

// Settles whether the finger is going round the rim or across, from its first few pixels
static void decideDrag(int16_t x, int16_t y) {
  const float dx = x - s_downX, dy = y - s_downY;
  if (dx * dx + dy * dy < DECIDE_PX * DECIDE_PX) return;
  const float rx = s_downX - CX, ry = s_downY - CY;
  const float r = sqrtf(rx * rx + ry * ry);
  const float sinA = r > 0 ? fabsf(rx * dy - ry * dx) / (r * sqrtf(dx * dx + dy * dy)) : 0;
  s_drag = r >= WHEEL_MIN_R && sinA >= WHEEL_TANGENT ? Drag::Wheel : Drag::Line;
  s_wheelAng = rimAngle(s_downX, s_downY);
  s_wheelAcc = 0;
}

static void noteTouchAt(int16_t x, int16_t y) {
  const int dx = x - s_downX, dy = y - s_downY;
  if (dx * dx + dy * dy > s_touchFar2) s_touchFar2 = dx * dx + dy * dy;
}

void input(const InputEvent& e) {
  s_lastInput = lv_tick_get();
  switch (e.type) {
    case Ev::Turn: {
      // Held, the twist does this (tick): a hand's own wobble mustn't move it as well
      if (hal::lifted()) {
        s_det.reset();
        break;
      }
      int n = s_det.feed(e.value, STEP_DEG);
      if (n && !step(n)) s_det.reset();  // at an end: it stops, it doesn't wind up
      break;
    }
    case Ev::TouchDown:
      s_dragX = s_downX = e.x;
      s_dragY = s_downY = e.y;
      s_touching = true;
      s_touchStepped = false;
      s_touchFar2 = 0;
      s_downAt = e.ms;
      s_looseTapAt = 0;
      s_drag = Drag::Undecided;
      s_wheelAcc = 0;
      break;
    case Ev::TouchMove: {
      noteTouchAt(e.x, e.y);
      if (s_drag == Drag::Undecided) decideDrag(e.x, e.y);
      if (s_drag == Drag::Undecided) break;
      if (s_drag == Drag::Wheel) {
        const int rx = e.x - CX, ry = e.y - CY;
        if (rx * rx + ry * ry < 30 * 30) break;  // too near the middle to tell which way it's going round
        const float a = rimAngle(e.x, e.y);
        s_wheelAcc += angleDiff(a, s_wheelAng);
        s_wheelAng = a;
        while (fabsf(s_wheelAcc) >= WHEEL_STEP_DEG) {
          const int dir = s_wheelAcc > 0 ? 1 : -1;
          s_wheelAcc -= dir * WHEEL_STEP_DEG;
          s_touchStepped = true;
          if (!step(dir)) s_wheelAcc = 0;  // at an end: it stops, it doesn't wind up
        }
        break;
      }
      // A finger dragged across: left or up is the next face, right or down the one before
      // (whichever way it moved most). A drag never counts as a tap, so nothing opens.
      const int dx = e.x - s_dragX, dy = e.y - s_dragY;
      const int d = abs(dx) >= abs(dy) ? -dx : -dy;
      if (abs(d) < STEP_PX) break;
      step(d > 0 ? 1 : -1);
      s_touchStepped = true;
      s_dragX = e.x;
      s_dragY = e.y;
      break;
    }
    case Ev::TouchUp:
      noteTouchAt(e.x, e.y);
      s_touching = false;
      s_twistOn = false;  // the press tipped it a little: start the twist afresh
      s_twistSettleAt = lv_tick_get() + TWIST_SETTLE_MS;
      // Not a drag, and close enough to a tap: open, unless a real Tap is right behind (tick)
      if (!s_touchStepped && s_touchFar2 <= LOOSE_TAP_PX * LOOSE_TAP_PX && e.ms - s_downAt <= LOOSE_TAP_MS)
        s_looseTapAt = lv_tick_get() | 1;
      break;
    case Ev::Swipe:
      // A flick too short or quick to drag a whole step still moves one (the same way as a drag)
      s_looseTapAt = 0;
      if (s_touchStepped) break;
      if (s_drag == Drag::Wheel) {
        if (fabsf(s_wheelAcc) >= WHEEL_FLICK_DEG) step(s_wheelAcc > 0 ? 1 : -1);
      } else {
        step(e.dir == 'l' || e.dir == 'u' ? 1 : -1);
      }
      break;
    case Ev::Tap:
    case Ev::Button:
      choose();
      break;
    case Ev::LongPress:  // (holding the button is power off: ui.cpp sends that there first)
      close();
      break;
    default:
      break;
  }
}

static float wrap180(float d) {
  while (d > 180) d -= 360;
  while (d < -180) d += 360;
  return d;
}

// Held up: twist it past a step and back for one face; keep it twisted and it carries on. The
// middle is wherever it rests when picked up or after a finger leaves the glass (pressing tips it),
// and follows a hand that slowly drifts.
static void twistTick(uint32_t now) {
  float a;
  if (!hal::heldDial(&a) || s_touching) {
    s_twistOn = false;
    s_twistSettleAt = now + TWIST_SETTLE_MS;
    return;
  }
  if (!s_twistOn || (int32_t)(now - s_twistSettleAt) < 0) {
    s_twistRest = a;
    s_twistDir = 0;
    s_twistOn = (int32_t)(now - s_twistSettleAt) >= 0;
    return;
  }
  const float d = wrap180(a - s_twistRest) * (g_model.flip ? -1.0f : 1.0f) * g_model.sens;
  if (fabsf(d) < TWIST_REST_DEG) {
    s_twistDir = 0;
    s_twistRest += 0.02f * wrap180(a - s_twistRest);
    return;
  }
  const int dir = d >= TWIST_STEP_DEG ? 1 : d <= -TWIST_STEP_DEG ? -1 : 0;
  if (!dir) return;  // between rest and a step
  if (dir != s_twistDir) {
    s_twistDir = dir;
    s_twistAt = now;
    s_twistRepeats = 0;
  } else if (now - s_twistAt >= (s_twistRepeats ? TWIST_REPEAT_MS : TWIST_REPEAT_FIRST_MS)) {
    s_twistAt = now;
    s_twistRepeats++;
  } else {
    return;
  }
  s_lastInput = now;
  step(dir);  // at an end it just stops there
}

void tick(uint32_t now) {
  if (!s_open) return;
  // The hint says what works the way it's being held
  const bool held = hal::lifted();
  if (held != s_hintHeld) {
    s_hintHeld = held;
    setText(s_hint, held ? "Twist or swipe \xC2\xB7 Tap: open" : "Turn or swipe \xC2\xB7 Tap: open");
  }
  if (s_looseTapAt && now - s_looseTapAt >= LOOSE_TAP_WAIT_MS) {
    choose();
    return;
  }
  twistTick(now);
  if ((int32_t)(now - s_lastInput) > 8000) close();
}

// ---------------------------------------------------------------- glyphs

void drawGlyph(FaceId f, lv_obj_t* p, float k) {
  lv_obj_update_layout(p);
  float cx = lv_obj_get_width(p) / 2.0f, cy = lv_obj_get_height(p) / 2.0f;
  auto S = [k](float v) { return (int)lroundf(v * k); };
  switch (f) {
    case F_ASSISTANT:
      s_spark.create(p, COL_CLAUDE);
      s_spark.draw(cx, cy, S(66), 0);
      break;
    case F_HOME: {
      lv_obj_t* l = box(p, S(34), S(84), COL_YELLOW, LV_RADIUS_CIRCLE);
      center(l, -S(36), 0);
      lv_obj_t* r = box(p, S(34), S(84), COL_YELLOW, LV_RADIUS_CIRCLE);
      center(r, S(36), 0);
      break;
    }
    case F_CONTROLS: {
      lv_obj_t* a = arc(p, S(60), S(12), COL_YELLOW);
      arcTrack(a, COL_GREY4, 210, 510);
      arcSpan(a, 210, 400);
      lv_obj_t* n = label(p, &nunito_28, COL_WHITE, "21");
      center(n, 0, 0);
      break;
    }
    case F_WIDGETS: {
      // a reading over two states
      lv_obj_t* n = label(p, &nunito_40, COL_WHITE, "23\xC2\xB0");
      center(n, 0, -S(34));
      const uint32_t tones[2] = {COL_GREEN, COL_CLAUDE};
      for (int i = 0; i < 2; i++) {
        lv_obj_t* d = circle(p, S(14), tones[i]);
        center(d, -S(46), S(20) + i * S(30));
        lv_obj_t* bar = box(p, S(72), S(10), COL_GREY2, LV_RADIUS_CIRCLE);
        center(bar, S(10), S(20) + i * S(30));
      }
      break;
    }
    case F_TIMER: {
      lv_obj_t* a = arc(p, S(58), S(14), COL_YELLOW);
      arcTrack(a, COL_GREY3, 0, 360);
      arcSpan(a, 0, 250);
      lv_obj_t* n = label(p, &nunito_28, COL_WHITE, "10");
      center(n, 0, 0);
      break;
    }
    case F_STATUS: {
      lv_obj_t* c = ringOutline(p, S(128), S(6), COL_GREY1);
      center(c, 0, 0);
      lv_obj_t* w = label(p, &lv_font_montserrat_48, COL_WHITE, LV_SYMBOL_WIFI);
      center(w, 0, 0);
      break;
    }
    case F_SPIN: {
      for (int i = 0; i < 8; i++) {
        lv_obj_t* a = arc(p, S(56), S(30), i % 2 == 0 ? COL_YELLOW : COL_GREY3, false);
        arcSpan(a, i * 45 + 2, i * 45 + 43);
      }
      lv_obj_t* n = line(p, s_needlePts, S(9), COL_WHITE);
      float x, y;
      polar(55, S(36), &x, &y, (int)cx, (int)cy);
      setLine(n, s_needlePts, cx, cy, x, y);
      lv_obj_t* hub = circle(p, S(18), COL_WHITE);
      center(hub, 0, 0);
      break;
    }
    case F_DICE: {
      lv_obj_t* d = box(p, S(108), S(108), COL_WHITE, S(22));
      center(d, 0, 0);
      const int pos[5][2] = {{-1, -1}, {1, -1}, {0, 0}, {-1, 1}, {1, 1}};
      for (auto& q : pos) {
        lv_obj_t* pip = circle(d, S(18), COL_BG);
        center(pip, q[0] * S(29), q[1] * S(29));
      }
      break;
    }
    case F_PONG: {
      lv_obj_t* t = arc(p, S(68), S(2), COL_GREY3);
      arcSpan(t, 0, 360);
      lv_obj_t* a = arc(p, S(68), S(10), COL_YELLOW);
      arcSpan(a, 40, 80);
      lv_obj_t* b = arc(p, S(68), S(10), COL_YELLOW);
      arcSpan(b, 220, 260);
      lv_obj_t* ball = circle(p, S(16), COL_WHITE);
      center(ball, -S(12), -S(18));
      break;
    }
    default:
      break;
  }
}

}  // namespace picker
}  // namespace ui
