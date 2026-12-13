// Widgets: cards from the hub's plugins, one per page: a reading at a glance with a few states under
// it (the pool and its pumps), and a thermostat whose set temperature you turn. Swipe for the next.
#include <stdio.h>
#include <string.h>
#include "ui_common.h"

namespace ui {
namespace {

constexpr float RING_FROM = 210.0f;
constexpr float RING_SPAN = 300.0f;
constexpr int RING_R = 200;
constexpr int VALUE_Y = 140;
constexpr int ROW_Y = 240;        // the first row's middle
constexpr int ROW_PITCH = 34;
constexpr int ROW_LEFT = 92;
constexpr int ROW_RIGHT = 374;
constexpr uint32_t TURN_SHOW_MS = 1500;  // after the last detent, the target gives way to the reading

struct RowView {
  lv_obj_t* dot;
  lv_obj_t* label;
  lv_obj_t* value;
};

lv_obj_t* root;
lv_obj_t* ring;
lv_obj_t* knob;
lv_obj_t* titleLbl;
lv_obj_t* valueLbl;
lv_obj_t* unitLbl;
lv_obj_t* captionLbl;
RowView rows[MAX_WIDGET_ROWS];
lv_obj_t* dots;
lv_obj_t* hint;
lv_obj_t* empty;

int page = 0;
int shownDots = -1, shownPage = -1;
float localV = 0;        // the dial's value as the person turns it
uint32_t localAt = 0;    // when they last turned it
Detents det;
Detents pageDet;

const Widget* cur() { return page < g_model.wdgCount ? &model_widgets()[page] : nullptr; }

// The control the card's dial turns: a Num control the hub listed
Control* dialOf(const Widget& w) {
  if (!w.ctl[0]) return nullptr;
  for (int i = 0; i < g_model.ctlCount; i++)
    if (!strcmp(g_model.ctls[i].id, w.ctl) && g_model.ctls[i].kind == CtlKind::Num) return &g_model.ctls[i];
  return nullptr;
}

bool turning() { return localAt && lv_tick_elaps(localAt) < TURN_SHOW_MS; }

float dialValue(const Control& c) { return turning() ? localV : c.v; }

void fmtNum(const Control& c, float v, char* buf, size_t n) {
  if (c.step < 1.0f) snprintf(buf, n, "%.1f", (double)v);
  else snprintf(buf, n, "%d", (int)lroundf(v));
}

uint32_t toneColor(uint8_t tone) {
  switch (tone) {
    case 2: return COL_GREEN;
    case 3: return COL_CLAUDE;
    case 4: return COL_RED;
    default: return COL_GREY2;
  }
}

bool isTemperature(const char* unit) { return strstr(unit, "\xC2\xB0") != nullptr; }  // a degree sign

void renderDots() {
  int n = g_model.wdgCount;
  if (n == shownDots && page == shownPage) return;
  shownDots = n;
  shownPage = page;
  lv_obj_clean(dots);
  if (n <= 1) return;
  const float spacing = 9.0f;
  float start = 180.0f + spacing * (n - 1) / 2.0f;  // bottom of the rim, left to right
  for (int i = 0; i < n; i++) {
    bool on = i == page;
    lv_obj_t* d = circle(dots, on ? 12 : 7, on ? COL_YELLOW : COL_GREY2);
    float x, y;
    polar(start - i * spacing, 214, &x, &y);
    at(d, (int)x, (int)y);
  }
}

void renderGauge(const Widget& w, const Control* dial) {
  hide(ring, !w.gauge);
  bool mark = w.gauge && (dial || w.hasMark);
  hide(knob, !mark);
  if (!w.gauge) return;
  const float span = w.gmax - w.gmin;
  float f = span > 0 ? clampf((w.gval - w.gmin) / span, 0, 1) : 0;
  arcSpan(ring, RING_FROM, RING_FROM + RING_SPAN * f);
  bool warm = isTemperature(w.unit) || (dial && isTemperature(dial->unit));
  lv_obj_set_style_arc_color(ring, rgb(warm ? COL_CLAUDE : COL_YELLOW), LV_PART_INDICATOR);
  if (mark) {
    float m = dial ? dialValue(*dial) : w.gmark;
    float fm = span > 0 ? clampf((m - w.gmin) / span, 0, 1) : 0;
    float x, y;
    polar(RING_FROM + RING_SPAN * fm, RING_R, &x, &y);
    at(knob, (int)lroundf(x), (int)lroundf(y));
    lv_obj_set_style_bg_color(knob, rgb(turning() ? (warm ? COL_CLAUDE : COL_YELLOW) : COL_WHITE), 0);
  }
}

void render() {
  const Widget* w = cur();
  hide(empty, w != nullptr);
  hide(titleLbl, !w);
  hide(valueLbl, !w);
  hide(captionLbl, !w);
  if (!w) {
    hide(ring, true);
    hide(knob, true);
    hide(unitLbl, true);
    for (auto& r : rows) {
      hide(r.dot, true);
      hide(r.label, true);
      hide(r.value, true);
    }
    setText(hint, "");
    renderDots();
    return;
  }
  // with no hub the card keeps its last reading, greyed, and the dial does nothing
  const bool live = g_model.linked;
  Control* dial = live ? dialOf(*w) : nullptr;
  const bool setting = dial && turning();
  setHeader(titleLbl, w->title);

  // The reading, or the target while the dial turns
  char buf[64];
  if (setting) fmtNum(*dial, localV, buf, sizeof buf);
  else snprintf(buf, sizeof buf, "%s", w->value[0] ? w->value : "-");
  // the big digits font has 0-9, minus and colon only (no decimal point)
  const bool big = strspn(buf, "0123456789-") == strlen(buf) && strlen(buf) <= 4;
  lv_obj_set_style_text_font(valueLbl, big ? &nunito_digits_110 : &nunito_64, 0);
  lv_obj_set_style_text_color(valueLbl, rgb(setting ? (isTemperature(dial->unit) ? COL_CLAUDE : COL_YELLOW) : live ? COL_WHITE : COL_GREY1), 0);
  setText(valueLbl, buf);
  at(valueLbl, CX, VALUE_Y);

  const char* unit = setting ? dial->unit : w->unit;
  hide(unitLbl, !unit[0] || (!w->value[0] && !setting));
  setText(unitLbl, unit);
  lv_obj_update_layout(valueLbl);
  lv_obj_align_to(unitLbl, valueLbl, LV_ALIGN_OUT_RIGHT_TOP, 4, big ? 8 : 10);

  // Under it: the caption, or with a dial "<caption> <value><unit>" ("Set 39.5°C")
  if (!live) {
    snprintf(buf, sizeof buf, "No hub: last reading");
  } else if (setting) {
    snprintf(buf, sizeof buf, "Set to");
  } else if (dial) {
    char num[16];
    fmtNum(*dial, dial->v, num, sizeof num);
    snprintf(buf, sizeof buf, "%s%s%s%s", w->caption, w->caption[0] ? " " : "", num, dial->unit);
  } else {
    snprintf(buf, sizeof buf, "%s", w->caption);
  }
  setText(captionLbl, buf);
  at(captionLbl, CX, big ? 208 : 196);

  for (int i = 0; i < MAX_WIDGET_ROWS; i++) {
    RowView& r = rows[i];
    const bool on = i < w->nrows;
    hide(r.label, !on);
    hide(r.value, !on);
    hide(r.dot, !on || w->rows[i].tone == 0);
    if (!on) continue;
    const WidgetRow& row = w->rows[i];
    setText(r.label, row.label);
    setText(r.value, row.value);
    lv_obj_set_style_bg_color(r.dot, rgb(toneColor(row.tone)), 0);
    lv_obj_set_style_text_color(r.value, rgb(row.tone == 1 ? COL_GREY1 : row.tone == 4 ? COL_RED : COL_WHITE), 0);
  }

  renderGauge(*w, dial);
  setText(hint, dial ? "Turn to set" : g_model.wdgCount > 1 ? "Swipe for more" : "");
  renderDots();
}

void create(lv_obj_t* r) {
  root = r;
  model_widgets();  // allocate the cards now, at boot
  ring = arc(root, RING_R, 16, COL_CLAUDE);
  arcTrack(ring, COL_GREY4, RING_FROM, RING_FROM + RING_SPAN);
  knob = circle(root, 28, COL_WHITE);
  lv_obj_set_style_border_width(knob, 5, 0);
  lv_obj_set_style_border_color(knob, rgb(COL_BG), 0);
  lv_obj_set_style_border_opa(knob, LV_OPA_COVER, 0);
  titleLbl = header(root, "");
  valueLbl = label(root, &nunito_64, COL_WHITE, "");
  unitLbl = label(root, &nunito_28, COL_GREY1, "");
  captionLbl = label(root, &nunito_22, COL_GREY1, "");
  lv_obj_set_width(captionLbl, 300);
  lv_label_set_long_mode(captionLbl, LV_LABEL_LONG_DOT);
  lv_obj_set_style_text_align(captionLbl, LV_TEXT_ALIGN_CENTER, 0);
  for (int i = 0; i < MAX_WIDGET_ROWS; i++) {
    const int y = ROW_Y + i * ROW_PITCH;
    RowView& rv = rows[i];
    rv.dot = circle(root, 12, COL_GREY2);
    at(rv.dot, ROW_LEFT + 6, y);
    rv.label = label(root, &nunito_22, COL_WHITE, "");
    lv_obj_set_width(rv.label, 170);
    lv_label_set_long_mode(rv.label, LV_LABEL_LONG_DOT);
    lv_obj_set_style_text_align(rv.label, LV_TEXT_ALIGN_LEFT, 0);
    lv_obj_set_pos(rv.label, ROW_LEFT + 22, y - 12);
    rv.value = label(root, &nunito_22, COL_WHITE, "");
    lv_obj_set_width(rv.value, 150);
    lv_label_set_long_mode(rv.value, LV_LABEL_LONG_DOT);
    lv_obj_set_style_text_align(rv.value, LV_TEXT_ALIGN_RIGHT, 0);
    lv_obj_set_pos(rv.value, ROW_RIGHT - 150, y - 12);
  }
  dots = plain(root);
  lv_obj_set_size(dots, LCD_W, LCD_H);
  empty = label(root, &nunito_22, COL_GREY1, "No widgets yet.\nPlugins on the hub add cards here.");
  lv_obj_set_style_text_align(empty, LV_TEXT_ALIGN_CENTER, 0);
  at(empty, CX, CY);
  hint = hintLabel(root, "", HINT_Y, 300);
}

void enter() {
  if (page >= g_model.wdgCount) page = 0;
  localAt = 0;
  det.reset();
  pageDet.reset();
  shownDots = -1;
  render();
}

void go(int dir) {
  int n = g_model.wdgCount;
  if (n <= 1) return;
  page = (page + dir + n) % n;
  localAt = 0;
  det.reset();
  hal::beep(Tone::Select);
  render();
  rise(valueLbl, dir > 0 ? 10 : -10, 180);
}

void input(const InputEvent& e) {
  const Widget* w = cur();
  if (!w) return;
  Control* dial = g_model.linked ? dialOf(*w) : nullptr;
  switch (e.type) {
    case Ev::Turn:
      if (dial) {
        int n = det.feed(e.value, 8.0f);
        if (!n) break;
        float base = dialValue(*dial);
        float v = clampf(base + n * dial->step, dial->min, dial->max);
        if (dial->step >= 1.0f) v = roundf(v / dial->step) * dial->step;
        if (v != base) {
          localV = v;
          localAt = lv_tick_get();
          hub::controlValue(dial->id, v);
          hal::beep(Tone::Tick);
          render();
        }
      } else {
        int n = pageDet.feed(e.value, 40.0f);
        if (n) go(n > 0 ? 1 : -1);
      }
      break;
    case Ev::Swipe:
      if (e.dir == 'l') go(1);
      else if (e.dir == 'r') go(-1);
      break;
    default:
      break;
  }
}

void update(uint32_t dirty) {
  if (dirty & (D_WDGS | D_CTLS | D_CTLV | D_LINK)) {
    if (page >= g_model.wdgCount) page = 0;
    render();
  }
}

void tick(uint32_t) {
  if (localAt && lv_tick_elaps(localAt) >= TURN_SHOW_MS) {
    localAt = 0;
    render();
  }
}

}  // namespace

const Face FACE_WIDGETS = {"widgets", "Widgets", create, enter, nullptr, input, update, tick};

}  // namespace ui
