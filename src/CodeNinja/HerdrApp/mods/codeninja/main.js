import { View, div } from "gpui-kit";
import { h_flex, v_flex, Input, InputState, ScrollHandle, Scrollbar, TextView } from "gpui-base";
import { checking, closeOverlay, nextCommand, props, run, setShared, settings, shared, theme, window } from "herdr";
import { agentTabs, canLaunch, connect, current, fresh, launchArgs, LauncherError, location, post, response, savedSessions, validate } from "./bridge.js";

// Snapshot content is plain text. Never interpret links, markup or actions in it.
const line = s => div().min_w(0).flex_none().child(typeof s === "string" && s ? s : "—");
const label = (t, s) => line(s).text_size(11.5).text_color(t.muted);
const row = () => h_flex().flex_none().items_center().min_w(0).gap(7);
const card = t => v_flex().min_w(0).flex_none().gap(6).p(11).rounded(9).bg(t.background).border_1().border_color(t.border);
const list = () => v_flex().p(12).gap(9);
// overflow_y_scrollbar wraps the element and loses its flex sizing. Size the
// viewport independently of the list so long histories can't push controls away.
const viewport = (id, content) => div().flex_1().min_h(0).min_w(0).relative().overflow_hidden()
  .child(content.id(id).absolute().inset_0().overflow_y_scroll())
  .child(Scrollbar.vertical(id).absolute().inset_0());
const section = (t, s) => label(t, s).font_semibold().pt(4);
const lastMessage = data => data.messages.length - 1 + (data.messagesTruncated ? 1 : 0);

function sessionClock(d) {
  if (!Number.isSafeInteger(d.elapsedMs)) return "--:--:--";
  const seconds = Math.floor((d.elapsedMs + Math.max(0, Date.now() - d.timestamp)) / 1000);
  return [Math.floor(seconds / 3600), Math.floor(seconds / 60) % 60, seconds % 60]
    .map(n => String(n).padStart(2, "0")).join(":");
}

// TextView supplies native selection, but accepts only HTML or Markdown. Keep
// message text literal, including anything that looks like a link or image.
function messageBody(id, text) {
  const escaped = text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
  return TextView.html(id, `<span>${escaped}</span>`).selectable(true).scrollable(false);
}

function button(t, id, text, click, primary = false) {
  const el = div().id(id).flex_none().rounded(7).px(9).py(6).text_size(12).font_medium()
    .bg(primary ? t.solid : t.raised).text_color(primary ? t.solid_foreground : t.foreground)
    .border_1().border_color(primary ? t.solid : t.border).child(text);
  return click ? el.cursor_pointer().hover(s => s.opacity(0.82)).on_click((_e, cx) => click(cx)) : el.opacity(0.5);
}

function finding(t, i) {
  const update = i.latestUpdateId && i.latestUpdateId !== i.idText;
  const by = [update && `#${i.latestUpdateId}`, update && i.author, i.time].filter(Boolean).join(" · ");
  return card(t)
    .child(row().child(line(`#${i.idText} · ${i.from}`).font_medium().flex_1()).child(label(t, i.status)))
    .child(line(i.text))
    .when(Boolean(i.assignee), el => el.child(label(t, `Assigned to ${i.assignee}${i.assigneeAvailable === false ? " (unavailable)" : ""}`)))
    .when(Boolean(by), el => el.child(label(t, by)))
    .when(Boolean(i.evidence && (update || i.evidence !== i.text)), el => el.child(line(`${i.status === "closed" ? "Disposition" : "Update"}: ${i.evidence}`)));
}

function verification(t, r) {
  return card(t).child(line(r.status).font_semibold()).child(line(r.text))
    .when(Boolean(r.idText), el => el.child(label(t, [`#${r.idText}`, r.from, r.time].filter(Boolean).join(" · "))));
}

function claimChange(t, c) {
  const who = c.action === "transfer" ? `${c.previousOwner} → ${c.newOwner}` : c.action === "claim" ? c.newOwner : c.previousOwner;
  return card(t).child(line(c.path)).child(label(t, [c.action, who, c.time].filter(Boolean).join(" · ")));
}

// Keep the expensive selectable rows mounted while the parent ticks its clock.
// A new snapshot can contain the same history with a different status.
function historyChanged(previous, next) {
  return !previous || previous.session !== next.session || previous.messagesTruncated !== next.messagesTruncated
    || previous.messages.length !== next.messages.length
    || next.messages.some((m, i) => m.id !== previous.messages[i].id);
}

class ChatLog extends View {
  init() {
    this.scroll = ScrollHandle.new();
    this.data = { messages: [] };
  }

  update(data) {
    const s = this.scroll;
    if (data.messages.length && (this.data.session !== data.session || s.offset().y + s.viewport_size().height >= s.content_size().height - 1))
      s.scroll_to_item(lastMessage(data));
    this.data = data;
  }

  render() {
    const t = theme(), { messages, messagesTruncated } = this.data;
    const compact = (this.pixels ?? 0) / (settings().zoom || 1) < 600;
    return viewport("chat", v_flex().p(8).gap(6).track_scroll(this.scroll)
      .when(messagesTruncated === true, el => el.child(label(t, "Older messages omitted to fit the live panel.")))
      .when(!messages.length, el => el.child(label(t, "No messages yet. Mention an agent or write to main.")))
      .children(messages.map(m => this.message(t, m, compact))))
      .id("chat-log").size_full().on_size_change(({ width }, cx) => {
        if (this.pixels !== width) { this.pixels = width; cx.notify(); }
      });
  }

  message(t, m, compact) {
    const id = `message-${this.data.session}-${m.id}`;
    const meta = row().gap(6)
      .child(label(t, `#${m.id}`).font_family("JetBrains Mono").w(44).text_right().truncate())
      .child(label(t, m.time).font_family("JetBrains Mono").w(58).whitespace_nowrap())
      .child(label(t, m.from).w(76).when(compact, el => el.flex_initial()).truncate().id(`sender-${id}`).tooltip(m.from)
        .font_semibold().text_color(m.from === "operator" ? t.accent : t.foreground));
    const copy = label(t, this.copied?.id === id ? "Copied" : "Copy").id(`copy-${id}`).w(44).whitespace_nowrap().text_center().rounded(4)
      .tooltip("Copy message text").cursor_pointer().hover(s => s.bg(t.hover).text_color(t.foreground))
      .on_click((_e, cx) => {
        cx.write_to_clipboard(m.text);
        const click = this.copied = { id };
        cx.notify();
        cx.timer.after(1500, cx => { if (this.copied === click) { this.copied = null; cx.notify(); } });
      });
    const body = v_flex().min_w(0).when(Boolean(m.tag), el => el.child(label(t, m.tag))).child(messageBody(id, m.text));
    if (compact) return v_flex().flex_none().min_w(0).gap(2).child(meta.child(div().flex_1()).child(copy)).child(body);
    return row().items_start().child(meta).child(body.flex_1()).child(copy);
  }
}

export default class CodeNinja extends View {
  init(_props, cx) {
    this.log = cx.new(ChatLog);
    this.questionScroll = ScrollHandle.new();
    this.tabScroll = ScrollHandle.new();
    this.width = 460;
    this.handle = cx.focus_handle();
    if (checking()) return;
    if (props()?.overlay) this.handle.focus();
    else cx.spawn(async () => {
      // Only an explicit keyboard handoff should put the cursor in this split.
      for (;;) {
        const command = await nextCommand();
        if (command == null) return;
        if (command === "focus") this.focusPanel();
      }
    });
    // Hidden copies retain their timers. Only start I/O from a shown render.
    cx.timer.every(1000, cx => {
      if (this.view?.place.target && window()?.visible) { this.view.due = true; cx.notify(); }
    });
  }

  focusPanel() {
    const v = this.view;
    if (!v || !current(v.place)) return;
    const key = v.page === "Questions" ? v.data?.questions.at(-1)?.id : "chat";
    const input = fresh(v.data) && v.confirm === undefined && v.fields.get(key);
    if (input) input.focus();
    else this.handle.focus();
  }

  close() { this.view = null; }

  visit(place, cx) {
    const old = this.view;
    if (!old || old.place.key !== place.key || (old.offline && old.place.folder !== place.folder)) {
      const next = this.view = { place, fields: new Map(), page: "Chat", due: true, offline: !place.target };
      if (old) cx.spawn(async () => {
        for (const input of old.fields.values()) { input.blur(); input.release(); }
        if (props()?.overlay && this.view === next && !place.target && old.page !== "Chat" && old.page !== "Questions" && current(place))
          this.handle.focus();
      });
    }
    const v = this.view;
    v.place = place;
    // A stale Core label shouldn't block saved sessions. Check the bridge again on
    // its normal timer, but only run the history command once per visit or refresh.
    if (v.offline && place.folder && v.history === undefined && !v.querying && current(place)) {
      v.querying = true;
      cx.spawn(async cx => {
        const history = await savedSessions(place).catch(() => null);
        v.querying = false;
        if (this.view !== v || !v.offline || !current(place)) return;
        v.history = history;
        cx.notify();
      });
    }
    if (v.pending?.paused && current(place)) {
      v.pending.paused = false;
      this.wait(v, v.pending, cx);
    }
    if (place.target && v.due && !v.loading && window()?.visible && !checking()) {
      v.loading = true;
      v.due = false;
      cx.spawn(async cx => {
        const data = await connect(place, () => this.view === v, v.session, v.data).catch(() => null);
        v.loading = false;
        if (this.view !== v || !current(place) || data === v.data || (!data && v.offline)) return;
        if (data) this.adopt(v, data);
        else {
          v.offline = true;
          for (const input of v.fields.values()) input.blur();
          v.data = v.confirm = v.launching = v.error = undefined;
        }
        cx.notify();
      });
    }
    return v;
  }

  showQuestions(v, ids) {
    // Leave the launch confirmation and its Enter key in place. Unseen
    // questions will still count as new once it closes.
    if (v.confirm !== undefined) return;
    const next = ids.findIndex(id => !v.seenQuestions.includes(id));
    v.seenQuestions = ids;
    if (!ids.length && v.page === "Questions") v.page = v.returnPage ?? "Chat";
    if (next < 0) return;
    if (v.page !== "Questions") v.returnPage = v.page;
    v.page = "Questions";
    // A previous answer might scroll away. Chat stays on screen and keeps its keyboard.
    for (const [key, input] of v.fields) if (key !== "chat") input.blur();
    this.questionScroll.scroll_to_item(next);
  }

  adopt(v, data) {
    const changed = v.session !== data.session;
    const from = v.page;
    if (v.offline || changed) v.confirm = v.launching = v.error = v.history = undefined;
    v.offline = v.hidden = false;
    if (v.place.chatFor) v.place.project = canLaunch(data, null) ? data.project : null;
    if (changed) {
      v.session = data.session;
      v.page = "Chat";
      v.pending = v.returnPage = undefined;
      v.seenQuestions = [];
    }
    const questions = data.questions.map(q => q.id);
    const ids = ["chat", ...questions];
    for (const [key, input] of v.fields) {
      if (changed || !ids.includes(key)) { input.blur(); input.release(); v.fields.delete(key); }
    }
    this.showQuestions(v, questions);
    if (props()?.overlay && ((changed && v.data) || (from === "Questions" && v.page !== from && !v.typingChat))) this.handle.focus();
    // Drafts belong to a visit, a session and one question. They aren't stored
    // in the workspace or copied into a replacement question on cancellation.
    for (const key of ids) {
      if (v.fields.has(key)) continue;
      const input = InputState.new({ placeholder: key === "chat" ? "Message @main or @agent-1" : "Type a reply" });
      if (key === "chat") {
        input.on("focus", () => { v.typingChat = true; });
        input.on("blur", () => { v.typingChat = false; });
      }
      input.on("submit", (_e, cx) => this.send(v, key, input, null, cx));
      v.fields.set(key, input);
    }
    if (historyChanged(v.data, data)) {
      this.log.set_props({ session: data.session, messages: data.messages, messagesTruncated: data.messagesTruncated === true });
    }
    v.data = data;
  }

  send(v, key, input, option, cx) {
    const data = v.data, question = data?.questions.find(q => q.id === key);
    if (this.view !== v || v.pending || !fresh(data) || !current(v.place) || v.fields.get(key) !== input
        || (key !== "chat" && (v.page !== "Questions" || !question))) return;
    const value = option ?? input.value();
    v.error = validate(data, question, value);
    if (v.error) { cx.notify(); return; }
    const pending = { key, input, value, option, until: Date.now() + 10000 };
    v.pending = pending;
    cx.notify();
    cx.spawn(async cx => {
      const active = () => this.view === v && v.pending === pending;
      const id = await post(v.place, data, question, value, active).catch(() => undefined);
      if (!active()) return;
      if (id) { pending.id = id; this.wait(v, pending, cx); return; }
      v.error = id === null ? "Session or question changed. Check the latest details."
        : "Could not submit. Check the session and any pending message.";
      v.pending = null;
      v.due = true;
      cx.notify();
    });
  }

  wait(v, pending, cx) {
    cx.timer.after(350, cx => cx.spawn(async cx => {
      if (this.view !== v || v.pending !== pending) return;
      if (!current(v.place)) { pending.paused = true; return; }
      const result = await response(v.place, pending.id).catch(() => null);
      if (this.view !== v || v.pending !== pending) return;
      if (!result && Date.now() < pending.until) { this.wait(v, pending, cx); return; }
      v.pending = null;
      v.error = result ? result.error : "No confirmation. Check the session before sending again.";
      if (result?.error === null && pending.option == null && v.fields.get(pending.key) === pending.input && pending.input.value() === pending.value)
        pending.input.set_value("");
      v.due = true;
      cx.notify();
    }));
  }

  composer(t, v, key) {
    const input = v.fields.get(key);
    return row().child(Input.new(input).flex_1().min_w(0).h(32).px(9).rounded(7).border_1().border_color(t.input).bg(t.background)
      .text_size(13).text_color(t.foreground))
      .child(button(t, `send-${key}`, key === "chat" ? "Send" : "Reply", !v.pending && (cx => this.send(v, key, input, null, cx)), true));
  }

  chat(t, v) {
    return v_flex().flex_1().min_w(0).min_h(66).overflow_hidden()
      .child(div().flex_1().min_h(0).min_w(0).child(this.log))
      .child(v_flex().flex_none().p(8).pt(3).child(this.composer(t, v, "chat")));
  }

  showAgent(v, place, child) {
    if (this.view !== v || !fresh(v.data) || !current(place) || !place.parent) return;
    const now = location(place);
    if (now.parent !== place.parent) return;
    // Never use an implicit pane: a click can focus the mod before this runs.
    if (!child) run("pane.focus", { pane: now.parent });
    else if (agentTabs(now, v.data).some(c => c.id === child.id && c.terminal === child.terminal && c.group === child.group))
      run("terminal.show", { pane: now.parent, terminal: child.terminal });
    else return;
    if (props()?.overlay) closeOverlay(props().overlay);
  }

  tabsEnabled() { return shared("codeninja.agentTabs") === true; }

  toggleTabs() { setShared("codeninja.agentTabs", !this.tabsEnabled()); }

  agents(t, v, children) {
    const place = v.place, active = children.findIndex(c => c.terminal === place.selected);
    const selected = children[active]?.terminal;
    if (selected !== v.lastTab && active >= 0) this.tabScroll.scroll_to_item(active);
    v.lastTab = selected;
    const tab = (child, i) => {
      const id = child?.id ?? "Main", member = child && v.data.agents.find(a => a.id === id);
      const state = child ? child.state || member?.state : v.data.state;
      const name = member?.name && member.name !== id ? member.name : "";
      const color = state === "running" ? t.working : t[state] ?? t.muted;
      return row().id(`agent-${child?.terminal ?? "main"}`).gap(5).h(27).px(8).rounded(5).cursor_pointer()
        .when(active === i, el => el.bg(t.selected)).hover(s => s.bg(t.hover))
        .tooltip([id, name, state, child ? "Show in the main pane" : "Return to CodeNinja"].filter(Boolean).join(" · "))
        .on_click(() => this.showAgent(v, place, child))
        .child(div().size(6).flex_none().rounded_full().bg(color))
        .child(line(id).font_medium().text_size(12))
        .when(Boolean(name), el => el.child(label(t, name).max_w(134).truncate()));
    };
    return row().px(9).h(34).border_b(1).border_color(t.border)
      .child(label(t, "Agents").font_semibold()).child(tab(null, -1))
      .child(h_flex().id("agent-tabs").min_w(0).flex_1().items_center().gap(3).overflow_x_scroll().track_scroll(this.tabScroll)
        .children(children.map(tab)));
  }

  questions(t, v) {
    return list().track_scroll(this.questionScroll).children(v.data.questions.map(q => card(t)
      .child(label(t, `Question from ${q.agent}`)).child(line(q.text).font_medium())
      .when(Number.isInteger(q.timeoutMinutes), el => el.child(label(t,
        `Timeout: ${q.timeoutMinutes} min. On timeout or disconnect, ${q.default ? "the default applies" : "the agent decides"}.`)))
      .children(q.options.map((option, i) => button(t, `choose-${q.id}-${i}`,
        `${i + 1}. ${option}${q.default === i + 1 ? "  ·  Default" : ""}`,
        !v.pending && (cx => this.send(v, q.id, v.fields.get(q.id), String(i + 1), cx)))))
      .when(Boolean(q.reply), el => el.child(label(t, "Reply from main")).child(line(q.reply)))
      .when(q.followUps === true, el => el.child(label(t, "You can also ask a follow-up.")))
      .child(this.composer(t, v, q.id))));
  }

  select(v, page, cx) {
    if (v.launching) return;
    if (page === "Questions" && v.page !== page) v.returnPage = v.page;
    v.page = page;
    v.confirm = undefined;
    this.handle.focus();
    cx.notify();
  }

  cancelLaunch(v, cx) {
    v.confirm = v.launching = undefined;
    cx.notify();
  }

  sessionKey(v, e, cx) {
    if (this.view !== v) return;
    // Escape bubbles from either input too. Dismiss one layer per press, never
    // close a terminal or turn a draft into an answer.
    if (e.key === "escape" || e.keystroke === "escape") {
      cx.stop_propagation();
      if (e.is_held) return;
      if (v.confirm !== undefined) this.cancelLaunch(v, cx);
      else if (fresh(v.data) && v.page !== "Chat") this.select(v, "Chat", cx);
      else if (props()?.overlay) closeOverlay(props().overlay);
      else if (v.offline) { v.hidden = true; cx.notify(); }
      return;
    }
    if (e.keystroke !== "enter" || !this.handle.is_focused()) return;
    if (v.offline && v.hidden) {
      cx.stop_propagation();
      if (!e.is_held) { v.hidden = false; cx.notify(); }
      return;
    }
    if (!current(v.place) || v.place.ambiguous) return;
    // Don't turn an Enter intended for a disconnected composer into a launch.
    if (v.place.target && (v.offline ? v.confirm === undefined : v.page !== "Sessions" || !fresh(v.data) || !canLaunch(v.data, null))) return;
    cx.stop_propagation();
    if (!e.is_held) this.launch(v, v.confirm ?? null, cx);
  }

  launch(v, id, cx) {
    if (this.view !== v || !current(v.place) || v.place.ambiguous || v.launching) return;
    v.error = undefined;
    if (v.confirm !== id) { v.confirm = id; this.handle.focus(); cx.notify(); return; }
    // A canceled lookup may finish after a second confirmation of the same id.
    const launch = v.launching = {};
    const data = v.offline ? v.history : v.data;
    cx.spawn(async cx => {
      let error = "Session changed. Check the latest list.";
      const args = await launchArgs(v.place, data, id).catch(reason => {
        error = reason instanceof LauncherError ? reason.message : "Unable to verify the session. Refresh the panel and try again.";
        return null;
      });
      if (v.launching !== launch) return;
      v.launching = undefined;
      if (this.view !== v || v.confirm !== id || !current(v.place)) return;
      v.confirm = undefined;
      if (args) {
        v.error = undefined;
        run("tab.new", args);
        if (props()?.overlay) closeOverlay(props().overlay);
      } else v.error = error;
      cx.notify();
    });
  }

  sessions(t, v, place) {
    const data = v.offline ? v.history : (fresh(v.data) ? v.data : null);
    const out = list().on_mouse_down("left", () => this.handle.focus());
    if (!place.space) return out.child(line("Select a local space")).child(label(t, "CodeNinja panels are local only."));
    if (v.confirm !== undefined) return out.child(card(t)
      .child(line(v.confirm ? "Resume in a new tab?" : "Start CodeNinja in a new tab?").font_semibold())
      .when(Boolean(v.confirm), el => el.child(line(v.confirm)))
      .child(label(t, (!v.confirm && v.offline ? place.folder : data?.project) || "Use the current folder"))
      .child(row().child(button(t, "cancel", "Cancel  Esc", cx => this.cancelLaunch(v, cx)))
        .child(button(t, "open", "New tab  ↵", !v.launching && (cx => this.launch(v, v.confirm, cx)), true))));
    if (v.offline) {
      out.child(line(place.target ? "Live panel disconnected" : "CodeNinja sessions").font_medium())
        .child(label(t, place.ambiguous ? (place.chatFor ? "Open the panel from the project folder for saved sessions." : "Focus the terminal for the project you want.")
          : data?.project || place.folder || "Select a project folder."))
        .child(label(t, "For Chat, enable herdr.panel or herdr.panes in CodeNinja and restart in a trusted project. An explicit herdr.panel: false disables Chat."));
      if (place.folder && !data) out.child(label(t, v.querying ? "Loading saved sessions…" : "History unavailable. Check that the updated CodeNinja CLI is on PATH."));
      if (data?.trusted === false) out.child(label(t, "Saved history requires a saved project trust grant. One-time trust ends on exit."));
    } else if (!data) out.child(line("Connecting…").font_medium());
    else out.child(section(t, "Current session")).child(card(t).child(line(data.project)).child(label(t, data.session)));
    if (!place.ambiguous && (v.offline || canLaunch(data, null)))
      out.child(button(t, "new", place.target && v.offline ? "New session" : "New session  ↵", cx => this.launch(v, null, cx), true));
    out.child(button(t, "toggle-agent-tabs", this.tabsEnabled() ? "Hide agent tabs" : "Show agent tabs", () => this.toggleTabs()));
    if (!place.chatFor) {
      out.child(section(t, "Local terminals"));
      for (const item of place.live) {
        out.child(button(t, `focus-${item.terminal}`, `${item.terminal}  ·  ${item.title}`, item.channel !== place.target?.channel && (() => {
          if (this.view !== v || !current(place)) return;
          if (location(place).live.some(t => t.terminal === item.terminal && t.channel === item.channel)) run("pane.focus", { terminal: item.terminal });
        })));
      }
      if (!place.live.length) out.child(label(t, "No local panels detected."));
    }
    if (v.offline && place.folder && !v.querying) out.child(button(t, "refresh", "Refresh history", cx => { v.history = v.error = undefined; cx.notify(); }));
    if (data && data.trusted !== false) {
      out.child(section(t, "Recent sessions in this project"));
      const recent = data.sessions.filter(s => canLaunch(data, s.id));
      for (const s of recent) out.child(card(t).child(line(s.id)).child(label(t, s.modified))
        .child(button(t, `resume-${s.id}`, "Resume…", cx => this.launch(v, s.id, cx))));
      if (!recent.length) out.child(label(t, "No other sessions available."));
    }
    return out;
  }

  statusBar(t, d, branch) {
    const bar = h_flex().id("status-bar").flex_1().min_w(0).h_full().items_center().gap(9).px(10)
      .text_size(12).whitespace_nowrap().overflow_x_scroll();
    if (!d) bar.child(line("CodeNinja").font_semibold());
    else {
      const git = d.git;
      // File and line counts describe CodeNinja's project, which can be a
      // different worktree from the shell that launched it.
      branch = git?.branch || branch;
      bar.child(line(sessionClock(d)).font_family("JetBrains Mono"))
        .child(line(d.state).font_semibold().text_color(t[d.state]))
        .child(label(t, d.mode))
        .child(label(t, `Turns ${d.turns ?? "?"}`))
        .child(label(t, `Agents ${d.activeAgents ?? "?"}`))
        .child(line(d.profile).font_medium())
        .child(label(t, d.model))
        .child(label(t, d.effort))
        .child(line(`Context ${d.contextFill ?? d.context}`).id("context")
          .tooltip(`Input ${d.input} · Output ${d.output} · Cost ${d.cost}`));
      if (git) {
        bar.child(label(t, `Files ${git.files}`));
        if (git.added != null && git.deleted != null) {
          bar.child(line(`+${git.added}`).text_color(t.ansi2)).child(line(`−${git.deleted}`).text_color(t.ansi1));
        }
      }
      if (branch) bar.child(row().gap(4).child(line("").font_family("Symbols Nerd Font").text_color(t.muted)).child(line(branch)));
    }
    return row().h(30).border_b(1).border_color(t.border).child(bar)
      .when(Boolean(props()?.overlay), el => el.child(button(t, "close", "×", () => closeOverlay(props().overlay)).py(2).mr(6)));
  }

  review(t, d) {
    const content = list().child(label(t, "Session history · local times · full reports in chat by message ID"));
    const group = (title, key, paint) => {
      const rows = d[key] ?? [], count = d.reviewCounts?.[key] ?? rows.length;
      const amount = rows.length < count ? `showing ${rows.length} of ${count}` : String(count);
      content.child(section(t, `${title} · ${amount}`)).children(rows.map(item => paint(t, item)));
    };
    group("Unresolved findings", "issues", finding);
    content.child(label(t, "All findings: ChatRead issues=all · one: ChatRead issue_id=<ID>"));
    group("Active file claims · this room", "claims", (t, c) => card(t).child(line(c.path)).child(label(t, c.owner)));
    if (d.verification) content.child(section(t, "Latest verification")).child(verification(t, d.verification));
    else {
      group("Main integration reports", "verificationReports", verification);
      group("Public build notices", "buildNotices", verification);
    }
    group("Closed findings", "closedIssues", finding);
    group("Recent claim actions · this room only", "claimHistory", claimChange);
    return content;
  }

  toolbar(t, v) {
    const d = v.data, place = v.place;
    const unresolved = d.reviewCounts?.issues ?? d.issues.length;
    const showMain = !this.tabsEnabled() && place.selected && agentTabs(place, d).some(c => c.terminal === place.selected);
    const toggle = (page, title) => div().id(`page-${page}`).min_w(0).px(7).py(4).rounded(5).cursor_pointer().text_size(12).font_medium()
      .when(v.page === page, el => el.bg(t.selected)).when(page === "Questions", el => el.text_color(t.blocked).font_semibold())
      .hover(s => s.bg(t.hover)).on_click((_e, cx) => this.select(v, v.page === page ? "Chat" : page, cx)).child(title);
    return row().h(33).px(6).gap(3).border_b(1).border_color(t.border)
      .when(Boolean(showMain), el => el.child(button(t, "back-to-main", "← Main", () => this.showAgent(v, place, null)).py(3)))
      .child(toggle("Chat", "Chat"))
      .child(div().id("goal").flex_1().min_w(0).truncate().text_size(12).text_color(t.muted)
        .when(Boolean(d.goal), el => el.tooltip(d.goal).child(d.goal)))
      .when(d.questions.length > 0, el => el.child(toggle("Questions", `Needs you (${d.questions.length})`)))
      .child(toggle("Review", unresolved ? `Review (${unresolved})` : "Review"))
      .child(toggle("Sessions", v.page === "Sessions" ? "Sessions  ×" : "Sessions")
        .when(v.page === "Sessions", el => el.tooltip("Hide sessions (Esc)")));
  }

  render(cx) {
    const t = theme(), place = location(this.view?.place), v = this.visit(place, cx);
    const d = fresh(v.data) ? v.data : null;
    const root = v_flex().id("codeninja").size_full().min_h(0).overflow_hidden().bg(t.surface).text_color(t.foreground).text_size(13)
      .on_size_change(({ width }, cx) => {
        if (this.width !== width) { this.width = width; cx.notify(); }
      })
      .track_focus(this.handle).on_key_down((e, cx) => this.sessionKey(v, e, cx));
    const children = d && this.tabsEnabled() ? agentTabs(v.place, d) : [];
    if (children.length) root.child(this.agents(t, v, children));
    root.child(this.statusBar(t, d, v.place.branch));
    if (d) root.child(this.toolbar(t, v));
    if (v.error || v.pending) root.child(label(t, v.error || "Waiting for confirmation…").px(10).py(3).text_color(v.error ? t.blocked : t.muted));
    if (!d) {
      if (v.offline && v.hidden) return root.child(row().p(8).child(button(t, "show-sessions", "Show sessions  ↵", cx => {
        v.hidden = false;
        this.handle.focus();
        cx.notify();
      })));
      return root.child(viewport("sessions", this.sessions(t, v, place)));
    }

    // Stretch both columns to the available height. When stacked, chat goes
    // last so the composer stays against the bottom edge in either layout.
    const chat = this.chat(t, v);
    if (v.page === "Chat") return root.child(chat);
    const wide = this.width / (settings().zoom || 1) >= 600;
    const content = v.page === "Sessions" ? this.sessions(t, v, place) : v.page === "Review" ? this.review(t, d) : this.questions(t, v);
    const companion = viewport(v.page.toLowerCase(), content).border_color(t.border)
      .when(wide, el => el.border_l(1)).when(!wide, el => el.border_b(1));
    return root.child((wide ? h_flex() : v_flex()).items_stretch().flex_1().min_h(0).min_w(0).overflow_hidden()
      .children(wide ? [chat, companion] : [companion, chat]));
  }
}
