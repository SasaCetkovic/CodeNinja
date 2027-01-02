// node --test tests/e2e/herdr/mod.mjs (Node 22.15+). No desktop, Core or provider required.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { registerHooks } from "node:module";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { before, beforeEach, test } from "node:test";

const folder = new URL("../../../src/CodeNinja/HerdrApp/mods/codeninja/", import.meta.url);
const channel = "a".repeat(32), question = "b".repeat(32), terminal = "t7";
const session = "01234567-abcd-1234-5678-0123456789ab", other = "01234567-abcd-1234-5678-0123456789ac";
const root = `/fixture/codeninja-live/${channel}`;
const group = "e".repeat(32);
const sample = () => ({ version: 1, channel, terminal, session, agentGroup: group, timestamp: Date.now(), project: "/a project/with spaces", state: "blocked",
  model: "Example", profile: "Example", mode: "edit", effort: "high", goal: "Run tests", context: "25%", input: "10", output: "20", cost: "$0.50",
  turns: 7, activeAgents: 1, elapsedMs: 90000000, contextFill: "32,000 / 128,000 tokens (25%)", git: { files: 3, added: 15, deleted: 4 },
  agents: [{ id: "agent-1", name: "Runner", state: "running" }], messages: [{ id: 1, from: "main", time: "15:12:34", text: "<a>plain text</a>" }],
  claims: [{ path: "test.cs", owner: "agent-1" }], issues: [{ id: 2, from: "main", text: "Look here", status: "open", assignee: "agent-1" }],
  verification: { status: "partial", text: "Build only" }, sessions: [{ id: other, modified: "2026-01-01" }],
  questions: [{ id: question, agent: "agent-1", text: "Which?", options: ["First", "Second"], default: 1, followUps: true, reply: "Details", timeoutMinutes: 5 }] });

// Give the unmodified mod the host calls it needs. Keep all files in memory and
// let the real app (when installed) validate the native controls separately.
let focus, records, files, bridge, Panel, calls, visible, launchers, history, queries;
let paneList, spaceFolder, overlay, chatFor, userHome, start;
export const nextCommand = async () => null;
export const knownAgents = async () => launchers;
export const home = () => userHome;
export const exec = async (command, args) => {
  queries.push([command, ...args]);
  return start(command);
};
export const appHome = () => "/fixture", checking = () => false, focused = () => focus, window = () => ({ visible });
export const spaces = () => [{ id: "s1", name: "Local", machine: null, folder: spaceFolder, tabs: [{ id: "a", name: "1" }] }];
const preferences = new Map();
export const shared = key => preferences.get(key), setShared = (key, value) => preferences.set(key, value);
export const panes = () => paneList, settings = () => ({ zoom: 1 });
export const terminals = () => records, props = () => ({ overlay, chatFor }), run = (...args) => calls.push(args);
export const readTextFile = async path => files.get(path) ?? null;
export const writeTextFile = async (path, text, expected) => {
  if ((files.get(path) ?? null) !== expected) throw new Error("Busy slot");
  files.set(path, text);
};
export class View {}
export const InputState = { new: () => ({ value() { return this.text; }, set_value(text) { this.text = text; },
  on(_event, submit) { this.submit = submit; }, focus() { this.focused = true; }, blur() { this.blurred = true; }, release() { this.released = true; } }) };
export const ScrollHandle = { new: () => ({ offset: () => ({ y: 0 }), viewport_size: () => ({ height: 0 }), content_size: () => ({ height: 0 }),
  scroll_to_item(index) { this.index = index; } }) };
export const Input = null, theme = null, Scrollbar = null;
// Record text and click targets for the chat row. Native sizing and styling
// methods are exercised separately by the isolated app check below.
const painted = [], clicks = new Map(), widths = [];
export const div = () => {
  let id;
  const el = new Proxy({
    id(value) { id = value; return el; },
    w(value) { widths.push(value); return el; },
    when(condition, build) { return condition ? build(el) : el; },
    child(value) { if (typeof value === "string") painted.push(value); return el; },
    on_click(callback) { clicks.set(id, callback); return el; }
  }, { get: (target, key) => target[key] ?? (() => el) });
  return el;
};
export const h_flex = div, v_flex = div;
export const TextView = { html(id, html) {
  const result = { id, html };
  painted.push(result);
  return { selectable(value) { result.selectable = value; return this; }, scrollable(value) { result.scrollable = value; return this; } };
} };
export const closeOverlay = id => calls.push(["closeOverlay", id]);

before(async () => {
  const hook = registerHooks({ resolve(specifier, context, next) {
    if (["herdr", "gpui-base", "gpui-kit"].includes(specifier)) return { url: import.meta.url, shortCircuit: true };
    return next(specifier, context);
  } });
  try {
    bridge = await import(new URL("bridge.js", folder));
    Panel = (await import(new URL("main.js", folder))).default;
  } finally { hook.deregister(); }
});
function publish(data) { files.set(`${root}/snapshot.json`, JSON.stringify(data)); }
beforeEach(() => {
  focus = { space: "s1", tab: "a", terminal, pane: "p1" };
  records = [{ address: terminal, state: "live", report: { app: "codeninja" }, labels: { "codeninja.bridge": channel } }];
  visible = true; files = new Map(); calls = []; launchers = []; queries = [];
  painted.length = 0;
  clicks.clear();
  paneList = [{ terminal, pane: "p1", tab: "a", branch: "feature/chat" }, { terminal: null, pane: "p2", tab: "a", mod: "codeninja" }];
  spaceFolder = overlay = null;
  chatFor = undefined;
  userHome = "/home/test";
  start = () => ({ code: 0, stdout: JSON.stringify(history) });
  history = { version: 1, project: sample().project, trusted: true, sessions: sample().sessions };
  publish(sample());
});

function context() {
  const tasks = [], timers = [];
  return { notifications: 0, notify() { this.notifications++; }, focuses: 0, focus_handle() { return { focus: () => this.focuses++, is_focused: () => !this.typing }; }, stop_propagation() { this.stopped = true; },
    new(ViewClass) {
      const view = new ViewClass();
      view.init();
      return { view, updates: 0, set_props(data) { this.updates++; view.update(data); } };
    },
    spawn(fn) { tasks.push(fn(this)); }, timer: { every() {}, after(_ms, fn) { timers.push(fn); } },
    async flush() { while (tasks.length) await tasks.shift(); }, async tick() { timers.shift()(this); await this.flush(); } };
}

const active = () => true;
const enter = { keystroke: "enter" };
const esc = { key: "escape", keystroke: "escape" };

test("chat shows number and time, makes text selectable and copies the original, not markup", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const message = { id: 25, time: "13:04:59", from: "agent-1", tag: "→ @main [request]", text: '<img src="file:///unsafe"> & *literal*' };
  panel.log.set_props({ session, messages: [message] });
  panel.log.view.message({}, message, false);
  assert.ok(painted.includes(message.tag));
  assert.ok(painted.includes("#25") && painted.includes(message.time) && painted.includes(message.from));
  const id = `message-${session}-25`;
  assert.deepEqual(painted.find(item => item.id === id), {
    id, html: '<span>&lt;img src="file:///unsafe"&gt; &amp; *literal*</span>', selectable: true, scrollable: false
  });
  cx.write_to_clipboard = value => { cx.copied = value; };
  clicks.get(`copy-${id}`)({}, cx);
  assert.equal(cx.copied, message.text);
  clicks.get(`copy-${id}`)({}, cx);
  await cx.tick();
  assert.equal(panel.log.view.copied.id, id);
  await cx.tick();
  assert.equal(panel.log.view.copied, null);
});

function reviewSample() {
  const data = sample(), time = "18:03:04", idText = "9007199254740993";
  data.messages.push({ id: Number(idText), idText, time, from: "main", text: "tested on Linux" });
  data.issues = [{ ...data.issues[0], idText: "2", latestUpdateId: "5", author: "agent-1", time, evidence: "Checks pending", assigneeAvailable: false }];
  data.closedIssues = [{ id: 1, idText: "1", from: "agent-2", status: "closed", text: "Failure", latestUpdateId: "4", author: "main", time,
    evidence: "Fixed <a>literally</a>" }];
  data.verificationReports = [{ idText, from: "main", time, status: "partial", text: "tested on Linux" }];
  data.buildNotices = [{ idText: "6", from: "verify", time, status: "build notice", text: "B2 recovered" }];
  data.claimHistory = [
    { seq: "3", time, action: "release", previousOwner: "main", newOwner: null, path: "other.cs" },
    { seq: "2", time, action: "transfer", previousOwner: "agent-2", newOwner: "main", path: "other.cs" },
    { seq: "1", time, action: "claim", previousOwner: null, newOwner: "agent-2", path: "other.cs" }];
  data.reviewCounts = { issues: 29, closedIssues: 54, verificationReports: 24, buildNotices: 2, claims: 1, claimHistory: 75 };
  return data;
}

test("Review displays exact IDs, separate histories and counts, then forgets them on a session change", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  publish(reviewSample());
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.select(v, "Review", cx);
  panel.toolbar({}, v);
  panel.review({}, v.data);
  assert.equal(v.data.messages[1].id, "9007199254740993");
  for (const part of ["Review (29)", "showing 1 of 29", "showing 1 of 54", "showing 3 of 75", "Assigned to agent-1 (unavailable)",
    "Disposition: Fixed <a>literally</a>", "Update: Checks pending", "release · main", "transfer · agent-2 → main", "claim · agent-2",
    "Main integration reports", "Public build notices", "tested on Linux", "B2 recovered", "#9007199254740993 · main · 18:03:04",
    "local times", "this room only", "ChatRead issues=all"]) assert.ok(painted.some(line => line.includes(part)), part);
  assert.ok(!painted.includes("Build only"));
  assert.deepEqual(calls, []);
  painted.length = 0;
  publish({ ...sample(), session: other, issues: [], claims: [] });
  v.due = true;
  panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  assert.equal(v.data.session, other);
  panel.toolbar({}, v);
  panel.review({}, v.data);
  assert.ok(painted.includes("Review") && painted.includes("Build only"));
  assert.ok(!painted.includes("tested on Linux") && !painted.includes("other.cs"));
});

test("Review reads only status and text from a legacy verification, even with malformed extra fields", async () => {
  const data = sample();
  data.verification = { ...data.verification, idText: "6", from: { toString: null }, time: ["12:00:00"] };
  publish(data);
  const frame = await bridge.connect(bridge.location(), active);
  new Panel().review({}, frame);
  assert.deepEqual(frame.verification, sample().verification);
  assert.ok(painted.includes("partial") && painted.includes("Build only"));
});

test("Review tolerates malformed optional fields without losing live chat, questions or legacy data", async () => {
  const place = bridge.location(), panel = new Panel();
  const old = await bridge.connect(place, active);
  panel.review({}, old);
  assert.ok(painted.includes("Look here") && painted.includes("Build only") && painted.includes("test.cs"));
  assert.equal(old.reviewCounts.issues, 1);
  painted.length = 0;
  publish({ ...sample(), closedIssues: {}, claimHistory: [{ action: "release", seq: "1", path: "a", previousOwner: {} }],
    issues: [null, "bad", { ...sample().issues[0], assignee: {}, time: [], evidence: 42, idText: "bad" }], claims: [null],
    verificationReports: [null, { idText: "1", from: "agent-1", status: "passed", text: "forged" }], buildNotices: [],
    reviewCounts: { issues: -1, claims: "44", buildNotices: 0.1 } });
  const data = await bridge.connect(place, active);
  assert.equal(data.questions[0].id, question);
  assert.equal(data.messages[0].text, sample().messages[0].text);
  assert.equal(data.reviewCounts.issues, 1);
  assert.equal(data.reviewCounts.claims, 0);
  assert.equal(data.issues[0].idText, "2");
  panel.review({}, data);
  assert.ok(painted.includes("Look here"));
  assert.ok(!painted.includes("forged") && !painted.includes("Build only") && !painted.join().includes("[object Object]"));
});

test("identical and status-only frames leave chat rendering and scroll position alone", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const poll = async () => {
    v.due = true;
    panel.visit(bridge.location(v.place), cx);
    await cx.flush();
  };
  const initial = v.data, notifications = cx.notifications, scroll = panel.log.view.scroll;
  assert.equal(scroll.index, 0);
  scroll.index = null;
  await poll();
  assert.equal(v.data, initial);
  assert.equal(cx.notifications, notifications);
  publish({ ...initial, mode: "ask" });
  await poll();
  assert.equal(v.data.mode, "ask");
  assert.equal(panel.log.updates, 1);
  assert.equal(scroll.index, null);
  scroll.content_size = () => ({ height: 900 });
  publish({ ...initial, messages: [...initial.messages, { ...initial.messages[0], id: 2 }] });
  await poll();
  assert.equal(panel.log.updates, 2);
  assert.equal(scroll.index, null, "new posts must not move a reader in scrollback");
  scroll.offset = () => ({ y: 900 });
  publish({ ...initial, messages: [...v.data.messages, { ...initial.messages[0], id: 3 }] });
  await poll();
  assert.equal(scroll.index, 2);
});

test("chat reserves the same columns across different numbers, times and senders", () => {
  const panel = new Panel();
  panel.init({}, context());
  for (const compact of [false, true]) {
    const columns = (id, time, from) => {
      widths.length = 0;
      panel.log.view.message({}, { id, time, from, text: "message" }, compact);
      return widths.slice();
    };
    const first = columns(1, "11:11:11", "main");
    assert.equal(first.length, 4); // number, time, sender, copy
    assert.deepEqual(columns(1234, "08:08:08", "agent-123"), first);
    assert.deepEqual(columns(32, undefined, "operator"), first);
  }
});

test("the status line keeps the same field order and advances past 24 hours at any width", t => {
  const panel = new Panel();
  const data = { ...sample(), profile: "dev", model: "model-x" };
  t.mock.method(Date, "now", () => data.timestamp + 2000);
  for (const width of [460, 1100]) {
    panel.width = width;
    painted.length = 0;
    panel.statusBar({}, data, "topic/test");
    assert.deepEqual(painted, ["25:00:02", "blocked", "edit", "Turns 7", "Agents 1", "dev", "model-x", "high",
      "Context 32,000 / 128,000 tokens (25%)", "Files 3", "+15", "−4", "", "topic/test"]);
  }
  painted.length = 0;
  panel.statusBar({}, { ...data, git: { files: 1, branch: "unborn" } }, "shell-checkout");
  assert.deepEqual(painted.slice(-3), ["Files 1", "", "unborn"]);
});

test("the status branch follows the linked terminal without discarding the draft on checkout", async () => {
  chatFor = terminal;
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  v.fields.get("chat").set_value("draft");
  paneList.push({ terminal: "t8", pane: "p3", tab: "a", branch: "sibling" });
  focus = { ...focus, pane: "p3", terminal: "t8" };
  for (const [width, branch] of [[460, "feature/chat"], [960, "main"], [960, null]]) {
    painted.length = 0;
    panel.width = width;
    paneList[0].branch = branch;
    const next = panel.visit(bridge.location(v.place), cx);
    panel.statusBar({}, next.data, next.place.branch);
    assert.equal(painted.includes(""), Boolean(branch));
    if (branch) assert.ok(painted.includes(branch));
    assert.ok(!painted.includes("sibling"));
    assert.equal(next.fields.get("chat").value(), "draft");
  }
});

test("Esc cancels confirmations before hiding Sessions, even from the chat input", async () => {
  const panel = new Panel(), cx = context();
  publish({ ...sample(), questions: [] });
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  v.fields.get("chat").set_value("keep this");
  panel.select(v, "Sessions", cx);
  for (const id of [null, other]) {
    panel.launch(v, id, cx);
    panel.sessionKey(v, esc, cx);
    assert.equal(cx.stopped, true);
    assert.equal(v.confirm, undefined);
    assert.equal(v.page, "Sessions");
    panel.sessionKey(v, { ...esc, is_held: true }, cx);
    assert.equal(v.page, "Sessions");
  }
  cx.typing = true;
  panel.sessionKey(v, esc, cx);
  assert.equal(v.page, "Chat");
  assert.equal(v.fields.get("chat").value(), "keep this");
  assert.deepEqual(calls, []);
});

test("Esc revokes a pending launch even if the same session is selected again", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.select(v, "Sessions", cx);
  panel.launch(v, other, cx);
  panel.launch(v, other, cx);
  panel.sessionKey(v, esc, cx);
  panel.launch(v, other, cx);
  await cx.flush();
  assert.deepEqual(calls, []);
  assert.equal(v.confirm, other);
});

test("Esc hides the standalone session picker without closing a terminal or starting a session", async () => {
  records = [];
  focus.cwd = history.project;
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.sessionKey(v, esc, cx);
  assert.equal(v.hidden, true);
  panel.sessionKey(v, enter, cx);
  assert.equal(v.hidden, false);
  assert.equal(v.confirm, undefined);
  assert.deepEqual(calls, []);
  overlay = "dialog";
  panel.sessionKey(v, esc, cx);
  assert.deepEqual(calls, [["closeOverlay", "dialog"]]);
});

test("after exit, list the lone saved session without a live channel and recheck it on Enter", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  focus.cwd = `${history.project}/src`;
  panel.visit(bridge.location(), cx);
  await cx.flush();
  assert.deepEqual(queries, []);
  records[0].report = null;
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  assert.equal(v.history.project, history.project);
  assert.deepEqual(v.history.sessions, history.sessions);
  assert.deepEqual(queries, [["codeninja", "integration", "sessions", "herdr-app", "--", focus.cwd]]);
  panel.visit(bridge.location(), cx);
  panel.launch(v, other, cx);
  assert.deepEqual(calls, []);
  panel.sessionKey(v, enter, cx);
  await cx.flush();
  assert.equal(queries.length, 2);
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: history.project, argv: ["codeninja", "--resume", other] }]]);
});

test("new and resumed sessions only open in new tabs; Shift+Enter never splits the picker", async () => {
  const argv = ["/usr/bin/env", "DOTNET_GCgen0size=2000000", "CodeNinja", "--mode", "edit"];
  launchers = [{ key: "codeninja", run: argv, installed: true }];
  chatFor = terminal;
  focus = { ...focus, pane: "p2", terminal: null };
  publish({ ...sample(), questions: [] });
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.select(v, "Sessions", cx);
  panel.launch(v, null, cx);
  assert.deepEqual(calls, []);
  panel.sessionKey(v, { keystroke: "shift-enter" }, cx);
  await cx.flush();
  assert.deepEqual(calls, []);
  assert.equal(v.confirm, null);
  panel.sessionKey(v, enter, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: history.project, argv }]]);
  // After /exit the picker can be the sole remaining pane.
  records = [];
  paneList.shift();
  const picker = panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  panel.launch(picker, other, cx);
  panel.sessionKey(picker, { keystroke: "shift-enter" }, cx);
  await cx.flush();
  assert.equal(calls.length, 1);
  assert.equal(picker.confirm, other);
  panel.sessionKey(picker, enter, cx);
  await cx.flush();
  assert.deepEqual(calls.slice(1), [["tab.new", { space: "s1", folder: history.project, argv: ["codeninja", "--resume", other] }]]);
  assert.equal(queries.length, 2);
});

test("closed history rejects stale sessions, changed folders, remote spaces and lost trust", async () => {
  records = [];
  focus.cwd = history.project;
  const place = bridge.location(), data = await bridge.savedSessions(place);
  history.trusted = false;
  assert.deepEqual((await bridge.savedSessions(place)).sessions, []);
  assert.equal(await bridge.launchArgs(place, data, other), null);
  history.trusted = true;
  history.sessions = [];
  assert.equal(await bridge.launchArgs(place, data, other), null);
  const seen = queries.length;
  focus.cwd = "/changed";
  assert.equal(await bridge.launchArgs(place, data, other), null);
  focus.space = "remote/s1";
  assert.equal(await bridge.savedSessions(bridge.location()), null);
  assert.equal(queries.length, seen);
});

test("Enter selects New session and confirms once; chat and question composers keep their Enter", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const live = panel.visit(bridge.location(), cx);
  await cx.flush();
  for (const page of ["Chat", "Questions", "Review"]) {
    live.page = page;
    panel.sessionKey(live, enter, cx);
    assert.equal(live.confirm, undefined);
    assert.equal(cx.stopped, undefined);
  }
  records = [];
  focus.cwd = history.project;
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.sessionKey(v, { keystroke: "shift-enter" }, cx);
  assert.equal(v.confirm, undefined);
  panel.sessionKey(v, enter, cx);
  assert.equal(v.confirm, null);
  assert.equal(cx.stopped, true);
  panel.sessionKey(v, { ...enter, is_held: true }, cx);
  await cx.flush();
  assert.deepEqual(calls, []);
  panel.sessionKey(v, enter, cx);
  panel.sessionKey(v, enter, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: focus.cwd, argv: ["codeninja"] }]]);
});
test("only a live local label is eligible; a mod split keeps the same target", async () => {
  const place = bridge.location();
  assert.equal(place.target.channel, channel);
  focus = { ...focus, terminal: null, pane: "p2" };
  assert.ok(bridge.current(place));
  focus = { ...focus, space: "remote/s1" };
  assert.deepEqual(bridge.location().live, []);
  assert.equal(await bridge.connect(place, active), null);
  focus = { ...focus, space: "s1", terminal: "remote/t7" };
  assert.equal(bridge.location().space, undefined);
  focus.terminal = terminal;
  records[0].state = "finished";
  assert.equal(bridge.location().target, undefined);
  records[0].state = "live";
  records[0].labels["codeninja.bridge"] = "../untrusted";
  assert.equal(bridge.location().target, undefined);
  assert.equal(files.size, 1);
});

test("an automatic split stays on its local parent across focus changes, exit and restart", async () => {
  chatFor = terminal;
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  paneList.push({ terminal: "t8", pane: "p3", tab: "a", cwd: "/sibling" });
  records.push({ ...records[0], address: "t8", labels: { "codeninja.bridge": question } });
  focus = { ...focus, pane: "p2", terminal: null };
  publish({ ...sample(), questions: [] });
  const visit = async () => {
    const v = panel.visit(bridge.location(panel.view?.place), cx);
    await cx.flush();
    return v;
  };
  const v = await visit();
  assert.equal(v.page, "Chat");
  assert.equal(v.data.terminal, terminal);
  assert.equal(cx.focuses, 0);
  focus = { ...focus, pane: "p3", terminal: "t8", cwd: "/sibling" };
  assert.equal(await visit(), v);
  const input = v.fields.get("chat");
  input.set_value("For main");
  input.submit({}, cx);
  await cx.flush();
  assert.equal(JSON.parse(files.get(`${root}/request.json`)).action, "chat");
  assert.equal(calls.length, 0);
  // A directly launched REPL takes its terminal pane with it on exit.
  const parent = paneList.shift();
  records.shift();
  const picker = await visit();
  assert.equal(picker.data, undefined);
  assert.equal(picker.pending, undefined);
  assert.equal(picker.place.target, undefined);
  assert.deepEqual(picker.place.live, []);
  assert.deepEqual(picker.history.sessions, history.sessions);
  assert.equal(queries[0].at(-1), history.project);
  assert.ok(input.released);
  assert.equal(await visit(), picker);
  const next = "c".repeat(32);
  paneList.push(parent);
  records.push({ ...records[0], address: terminal, labels: { "codeninja.bridge": next } });
  files.set(`/fixture/codeninja-live/${next}/snapshot.json`, JSON.stringify({ ...sample(), channel: next, questions: [] }));
  const restarted = await visit();
  assert.equal(restarted.page, "Chat");
  assert.equal(restarted.data.channel, next);
  assert.notEqual(restarted.fields.get("chat"), input);
  assert.equal(restarted.history, undefined);
  assert.equal(cx.focuses, 0);
});

const helper = (address, id) => ({ address, parent: terminal, keep: false, state: "live", status: "working", labels: { "codeninja.agent": `${group}:${id}` } });

test("agent tabs are opt-in and the preference is shared across panel copies", () => {
  const panel = new Panel();
  assert.equal(panel.tabsEnabled(), false);
  panel.toggleTabs();
  assert.equal(new Panel().tabsEnabled(), true);
  panel.toggleTabs();
  assert.equal(panel.tabsEnabled(), false);
  assert.deepEqual(calls, []);
});

test("Agents tabs switch the parent's display, not the chat, tab or layout", async () => {
  for (chatFor of [terminal, undefined]) {
    calls = [];
    focus = { space: "s1", tab: "a", terminal, pane: "p1" };
    records = [records[0], helper("t9", "agent-11"), helper("t8", "agent-2")];
    const panel = new Panel(), cx = context();
    panel.init({}, cx);
    const visit = () => panel.visit(bridge.location(panel.view?.place), cx);
    const v = visit();
    await cx.flush();
    const chat = v.fields.get("chat");
    chat.set_value("@main draft");
    const tabs = bridge.agentTabs(v.place, v.data);
    assert.deepEqual(tabs.map(t => t.id), ["agent-2", "agent-11"]); // includes children outside the chat roster
    const parent = v.place;
    focus = { ...focus, pane: "p2", terminal: null };
    assert.equal(visit(), v);
    panel.showAgent(v, parent, tabs[0]);
    assert.deepEqual(calls, [["terminal.show", { pane: "p1", terminal: "t8" }]]);
    focus = { ...focus, pane: "p1", terminal, shown: "t8" };
    assert.equal(visit(), v);
    assert.equal(v.place.selected, "t8");
    focus = { ...focus, pane: "p2", terminal: null, shown: null };
    assert.equal(visit().place.selected, "t8");
    panel.showAgent(v, v.place, null);
    assert.deepEqual(calls[1], ["pane.focus", { pane: "p1" }]);
    assert.equal(v.fields.get("chat").value(), "@main draft");
    assert.equal(v.page, "Questions");
    assert.deepEqual(queries, []);
  }
});

test("a tab cannot select a stale, remote, reassigned or separately kept helper", async () => {
  chatFor = terminal;
  const child = helper("t8", "agent-1");
  records.push(child);
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const place = bridge.location(), v = panel.visit(place, cx);
  await cx.flush();
  const [tab] = bridge.agentTabs(place, v.data);
  for (const patch of [{ address: "remote/t8" }, { state: "finished" }, { parent: "t2" }, { keep: true },
    { labels: { "codeninja.agent": `${channel}:agent-1` } }, { labels: {} }]) {
    records[1] = { ...child, ...patch };
    assert.deepEqual(bridge.agentTabs(bridge.location(), v.data), []);
    panel.showAgent(v, place, tab);
  }
  records[1] = helper("t9", "agent-1");
  panel.showAgent(v, place, tab);
  records[1] = child;
  paneList.push({ terminal: "t8", pane: "p3", tab: "a" });
  panel.showAgent(v, place, tab);
  paneList.pop();
  panel.adopt(v, { ...sample(), session: other, agentGroup: question });
  panel.showAgent(v, place, tab);
  panel.adopt(v, sample());
  paneList[0].pane = "p9";
  panel.showAgent(v, place, tab);
  panel.showAgent(v, place, null);
  assert.deepEqual(calls, []);
});

test("chat stays live beside questions, status, review and sessions without triggering a launch", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const chat = v.fields.get("chat"), answer = v.fields.get(question);
  answer.set_value("answer draft");
  for (const page of ["Questions", "Review", "Sessions"]) {
    panel.select(v, page, cx);
    cx.typing = true;
    chat.set_value(`from ${page}`);
    chat.submit({}, cx);
    panel.sessionKey(v, enter, cx);
    await cx.flush();
    const request = JSON.parse(files.get(`${root}/request.json`));
    assert.equal(request.action, "chat");
    assert.equal(request.text, `from ${page}`);
    assert.equal(v.confirm, undefined);
    files.delete(`${root}/request.json`);
    files.set(`${root}/response.json`, JSON.stringify({ id: request.id, error: null }));
    await cx.tick();
    panel.adopt(v, sample());
    assert.equal(v.page, page);
    assert.equal(answer.value(), "answer draft");
    assert.equal(panel.log.view.scroll.index, 0);
  }
  assert.deepEqual(calls, []);
});

test("a pinned split can list history even when the last OSC report outlives the bridge", async () => {
  chatFor = terminal;
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const draft = v.fields.get(question);
  files.clear();
  v.due = true;
  panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  const picker = panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  assert.ok(draft.blurred);
  assert.equal(picker.data, undefined);
  assert.deepEqual(picker.history.sessions, history.sessions);
  panel.sessionKey(picker, enter, cx);
  assert.equal(picker.confirm, undefined);
  assert.equal(cx.focuses, 0);
});

test("a pinned split never follows a remote address, another tab, or a sibling's project", async () => {
  chatFor = terminal;
  const place = bridge.location();
  assert.equal(place.target.terminal, terminal);
  paneList[0].tab = "elsewhere";
  paneList.push({ terminal: "t8", pane: "p3", tab: "a", cwd: "/sibling" });
  focus = { ...focus, pane: "p3", terminal: "t8", cwd: "/sibling" };
  records.push({ ...records[0], address: "t8", labels: { "codeninja.bridge": question } });
  assert.equal(await bridge.connect(place, active), null);
  assert.equal(bridge.location().target, undefined);
  assert.equal(await bridge.savedSessions(bridge.location()), null);
  paneList[0].tab = "a";
  for (chatFor of ["remote/t7", "", null, "../t7"]) assert.equal(bridge.location().space, undefined);
  chatFor = terminal;
  focus.space = "remote/s1";
  assert.equal(bridge.location().space, undefined);
  focus.space = "s1";
  focus.tab = "remote/a";
  assert.equal(bridge.location().space, undefined);
  assert.deepEqual(queries, []);
  assert.equal(files.size, 1);
});

test("only deliberate keyboard navigation into the lower split focuses a composer", async () => {
  chatFor = terminal;
  publish({ ...sample(), questions: [] });
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const chat = v.fields.get("chat");
  assert.equal(chat.focused, undefined);
  panel.focusPanel();
  assert.ok(chat.focused);
  panel.adopt(v, sample());
  const answer = v.fields.get(question);
  assert.equal(answer.focused, undefined);
  panel.focusPanel();
  assert.ok(answer.focused);
});

test("Chat is a fresh-session default; new question IDs interrupt once and restore the previous page", async () => {
  const panel = new Panel(), cx = context();
  const data = { ...sample(), questions: [], autoChat: true };
  publish(data);
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  assert.equal(v.page, "Chat");
  const draft = v.fields.get("chat"), first = sample().questions[0];
  draft.set_value("not an answer");
  panel.adopt(v, { ...data, questions: [first] });
  assert.equal(v.page, "Questions");
  assert.ok(!draft.blurred);
  panel.sessionKey(v, enter, cx);
  assert.equal(v.confirm, undefined);
  assert.ok(!v.pending);
  panel.adopt(v, data);
  assert.equal(v.page, "Chat");
  assert.equal(v.fields.get("chat").value(), "not an answer");
  assert.equal(cx.focuses, 0);
  panel.adopt(v, { ...data, questions: [first] });
  panel.select(v, "Review", cx);
  panel.adopt(v, { ...data, questions: [first] });
  assert.equal(v.page, "Review");
  const questions = [first, { ...first, id: "d".repeat(32), text: "Another?" }];
  panel.adopt(v, { ...data, questions });
  assert.equal(v.page, "Questions");
  assert.equal(panel.questionScroll.index, 1);
  panel.adopt(v, { ...data, questions: [questions[1]] });
  assert.equal(v.page, "Questions");
  panel.adopt(v, data);
  assert.equal(v.page, "Review");
  assert.equal(cx.focuses, 1); // only the explicit selection
  panel.adopt(v, { ...data, session: other });
  assert.equal(v.page, "Chat");
  panel.adopt(v, { ...data, session, autoChat: false });
  assert.equal(v.page, "Chat");
});

test("an arriving question preserves delivery confirmation and blurs an older answer before scrolling", async () => {
  chatFor = terminal;
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  publish({ ...sample(), questions: [] });
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const draft = v.fields.get("chat");
  draft.set_value("For main");
  draft.submit({}, cx);
  await cx.flush();
  const pending = v.pending;
  panel.adopt(v, sample());
  assert.equal(v.page, "Questions");
  assert.equal(v.pending, pending);
  files.set(`${root}/response.json`, JSON.stringify({ id: pending.id, error: null }));
  await cx.tick();
  assert.equal(v.pending, null);
  assert.equal(draft.value(), "");
  const answer = v.fields.get(question);
  answer.set_value("First answer");
  const [first] = sample().questions;
  panel.adopt(v, { ...sample(), questions: [first, { ...first, id: "f".repeat(32) }] });
  assert.equal(panel.questionScroll.index, 1);
  assert.ok(answer.blurred);
  assert.equal(answer.value(), "First answer");
  panel.adopt(v, { ...sample(), questions: [] });
  assert.equal(v.page, "Chat");
  assert.equal(cx.focuses, 0);
});

test("new questions wait behind an open launch confirmation, including the null New session choice", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  publish({ ...sample(), questions: [] });
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.select(v, "Sessions", cx);
  panel.launch(v, null, cx);
  panel.adopt(v, sample());
  assert.equal(v.page, "Sessions");
  assert.equal(v.confirm, null);
  panel.sessionKey(v, enter, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: sample().project, argv: ["codeninja"] }]]);
  panel.adopt(v, sample());
  assert.equal(v.page, "Questions");
  panel.sessionKey(v, enter, cx);
  assert.equal(v.confirm, undefined);
});

test("a live shell with the old label but no CodeNinja report offers a confirmed new session", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const previous = panel.visit(bridge.location(), cx);
  await cx.flush();
  records[0].program = { key: "codeninja" }; // argv fallback can outlast the OSC report
  records[0].report = null;
  const place = bridge.location(previous.place);
  assert.deepEqual(place.live, []);
  assert.equal(place.target, undefined);
  assert.equal(bridge.current(previous.place), false);
  const v = panel.visit(place, cx);
  panel.launch(v, null, cx);
  await cx.flush();
  assert.deepEqual(calls, []);
  panel.launch(v, null, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", argv: ["codeninja"] }]]);
  records[0].report = { app: "another" };
  assert.deepEqual(bridge.location().live, []);
});

test("no ping for stale, invalid, switched or hidden targets", async () => {
  const place = bridge.location();
  for (const patch of [{ timestamp: Date.now() - 15000 }, { channel: question }, { terminal: "t8" }, { version: 2 }, { session: "" }]) {
    publish({ ...sample(), ...patch });
    await assert.rejects(bridge.connect(place, active));
  }
  publish(sample());
  visible = false;
  assert.equal(await bridge.connect(place, active), null);
  visible = true;
  assert.equal(await bridge.connect(place, () => false), null);
  assert.equal(files.size, 1);
  assert.equal((await bridge.connect(place, active)).session, session);
  assert.match(files.get(`${root}/ping`), /^\d{13}$/);
  const recent = String(Date.now() - 300);
  files.set(`${root}/ping`, recent);
  publish({ ...sample(), session: other });
  await bridge.connect(place, active, session);
  assert.notEqual(files.get(`${root}/ping`), recent, "a session change requires its own heartbeat");
});

test("two visible panels can race to create or replace the same heartbeat", async () => {
  const place = bridge.location(), ping = `${root}/ping`;
  for (const previous of [undefined, session]) {
    if (previous) files.set(ping, String(Date.now() - 3000));
    const both = await Promise.all([bridge.connect(place, active, previous), bridge.connect(place, active, previous)]);
    assert.deepEqual(both.map(data => data.session), [session, session]);
    assert.ok(Number(files.get(ping)) >= both[0].timestamp);
  }
});

test("a competing heartbeat must be valid, recent and no older than the snapshot", async () => {
  const place = bridge.location(), ping = `${root}/ping`, now = Date.now();
  for (const [timestamp, contender] of [[now, "invalid"], [now, now + 60000], [now, now - 1], [now - 6000, now - 5000]]) {
    publish({ ...sample(), timestamp });
    files.delete(ping);
    const pending = bridge.connect(place, active);
    files.set(ping, String(contender));
    await assert.rejects(pending);
    assert.equal(files.get(ping), String(contender));
  }
});

test("re-read session and question before publishing, then use exclusive request + matching response", async () => {
  const place = bridge.location(), data = sample(), q = data.questions[0];
  const send = () => bridge.post(place, data, q, "2", active);
  publish({ ...data, session: other });
  assert.equal(await send(), null);
  publish({ ...data, questions: [{ ...q, options: ["Second", "First"] }] });
  assert.equal(await send(), null);
  publish(data);
  const request = send();
  records[0].labels["codeninja.bridge"] = question;
  assert.equal(await request, null);
  records[0].labels["codeninja.bridge"] = channel;
  const id = await send();
  assert.match(id, /^[a-zA-Z0-9]{8,64}$/);
  await assert.rejects(send(), /Busy slot/);
  assert.deepEqual(JSON.parse(files.get(`${root}/request.json`)), { version: 1, id, action: "answer", channel, session, question, text: "2" });
  files.set(`${root}/response.json`, JSON.stringify({ id: "previous", error: null }));
  assert.equal(await bridge.response(place, id), null);
});

test("drafts survive validation, rejection and edits during delivery; a session switch releases them", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const answer = v.fields.get(question);
  answer.set_value("x".repeat(4001));
  answer.submit({}, cx);
  assert.match(v.error, /4000/);
  assert.equal(answer.value().length, 4001);
  assert.equal(files.has(`${root}/request.json`), false);
  v.page = "Chat";
  const chat = v.fields.get("chat");
  for (const error of ["rejected", null]) {
    chat.set_value("@main first");
    chat.submit({}, cx); chat.submit({}, cx);
    await cx.flush();
    const request = JSON.parse(files.get(`${root}/request.json`));
    assert.deepEqual(request, { version: 1, id: v.pending.id, channel, session, action: "chat", text: "@main first" });
    files.delete(`${root}/request.json`);
    files.set(`${root}/response.json`, JSON.stringify({ id: request.id, error }));
    if (!error) chat.set_value("next draft");
    await cx.tick();
    assert.equal(v.error, error);
    assert.equal(chat.value(), error ? "@main first" : "next draft");
  }
  panel.adopt(v, { ...sample(), session: other });
  assert.ok(chat.released && answer.released);
  assert.notEqual(v.fields.get("chat"), chat);
});

test("new sessions use the local menu launcher as argv but do not override the mode on resume", async () => {
  const argv = ["/usr/bin/env", "DOTNET_GCgen0size=2000000", "CodeNinja", "--mode", "edit"];
  launchers = [{ key: "other", installed: true, run: ["other"] }, { key: "codeninja", installed: true, run: argv }];
  const place = bridge.location(), data = sample();
  assert.deepEqual(await bridge.launchArgs(place, data, null), { space: "s1", folder: data.project, argv });
  assert.deepEqual((await bridge.launchArgs(place, data, other)).argv, ["codeninja", "--resume", other]);
  records = [];
  assert.deepEqual(await bridge.launchArgs(bridge.location(), null, null), { space: "s1", argv });
  launchers = [{ key: "codeninja", installed: false, run: ["CodeNinja --mode edit"] }];
  await assert.rejects(bridge.launchArgs(bridge.location(), null, null), /programs.json/);
});

test("resume needs confirmation, the same project and a listed UUID; launch uses a fixed argv", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  assert.equal(bridge.canLaunch(v.data, "--trust"), false);
  assert.equal(bridge.canLaunch({ ...v.data, project: "relative" }, other), false);
  panel.launch(v, other, cx);
  await cx.flush();
  assert.deepEqual(calls, []);
  publish({ ...v.data, project: "/changed" });
  panel.launch(v, other, cx);
  await cx.flush();
  assert.deepEqual(calls, []);
  publish(v.data);
  panel.launch(v, other, cx); panel.launch(v, other, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: v.data.project, argv: ["codeninja", "--resume", other] }]]);
});

test("mouse-down on a mod split preserves the selected shell's history, click and confirmation", async () => {
  records = [];
  paneList[0].cwd = history.project;
  paneList.push({ terminal: "t8", pane: "p3", tab: "a", cwd: "/other" });
  spaceFolder = "/unrelated";
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const view = panel.visit(bridge.location(), cx);
  await cx.flush();
  focus = { ...focus, pane: "p2", terminal: null, cwd: null };
  assert.ok(bridge.current(view.place));
  panel.launch(view, other, cx);
  assert.equal(panel.visit(bridge.location(view.place), cx), view);
  assert.equal(view.confirm, other);
  assert.deepEqual(view.history.sessions, history.sessions);
  assert.equal(queries.length, 1);
  panel.sessionKey(view, enter, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: history.project, argv: ["codeninja", "--resume", other] }]]);
});

test("history follows the actual pane or swapped terminal, never a different agent block or sibling", async () => {
  records = [{ address: "t9", foreground: { cwd: "/swapped" }, cwd: "/launch" }];
  paneList[0].cwd = "/local";
  paneList.push({ terminal: "t8", pane: "p3", tab: "a", cwd: "/sibling" });
  focus.agent = "remote/t2";
  focus.cwd = "/foreign";
  spaceFolder = "/space";
  assert.equal(bridge.location().folder, "/local");
  focus.shown = "t9";
  assert.equal(bridge.location().folder, "/swapped");
  focus.shown = "t8";
  assert.equal(bridge.location().folder, "/sibling");
  focus.shown = null;
  paneList[0].cwd = null;
  assert.equal(bridge.location().folder, null);
  focus = { ...focus, pane: "p2", terminal: null };
  assert.equal(bridge.location().folder, "/sibling");
  paneList[0].cwd = "/local";
  const ambiguous = bridge.location();
  assert.equal(ambiguous.folder, null);
  assert.equal(await bridge.savedSessions(ambiguous), null);
  assert.equal(await bridge.launchArgs(ambiguous, null, null), null);
  assert.deepEqual(queries, []);
});

test("session discovery probes local install paths only on spawn failure, protecting option-like folders", async () => {
  records = [];
  focus.cwd = "/h";
  for (const [dir, programs] of [["/home/test", ["codeninja", "/home/test/.dotnet/tools/codeninja", "/home/test/.local/bin/codeninja", "/home/test/.local/bin/CodeNinja"]],
    ["C:\\Users\\test", ["codeninja", "C:\\Users\\test\\.dotnet\\tools\\codeninja.exe"]]]) {
    queries = [];
    userHome = dir;
    start = command => {
      if (command !== programs.at(-1)) throw new Error(`cannot run ${command}: not found`);
      return { code: 0, stdout: JSON.stringify(history) };
    };
    assert.deepEqual((await bridge.savedSessions(bridge.location())).sessions, history.sessions);
    assert.deepEqual(queries, programs.map(cmd => [cmd, "integration", "sessions", "herdr-app", "--", "/h"]));
  }
  for (const failure of [() => { throw new Error("codeninja took longer than 5 s and was stopped"); }, () => ({ code: 2 })]) {
    queries = [];
    start = failure;
    await assert.rejects(bridge.savedSessions(bridge.location()));
    assert.equal(queries.length, 1);
  }
});

test("overlay restores keyboard focus after composers and when switching to saved sessions", async () => {
  overlay = "dialog";
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  assert.equal(v.page, "Questions");
  assert.equal(cx.focuses, 1);
  panel.adopt(v, { ...sample(), questions: [] });
  assert.equal(v.page, "Chat");
  assert.equal(cx.focuses, 2);
  v.page = "Chat";
  panel.select(v, "Review", cx);
  assert.equal(cx.focuses, 3);
  records = [];
  panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  assert.equal(cx.focuses, 4);
});

test("a failed launch distinguishes launcher lookup from loss of the live session and clears errors on retry", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  const launch = async () => {
    panel.launch(v, null, cx);
    assert.equal(v.error, undefined);
    panel.launch(v, null, cx);
    await cx.flush();
  };
  launchers = [{ key: "codeninja", installed: false, run: ["codeninja"] }];
  await launch();
  assert.match(v.error, /PATH/);
  launchers = [];
  files.delete(`${root}/snapshot.json`);
  await launch();
  assert.match(v.error, /verify the session/);
  assert.equal(calls.length, 0);
  publish(sample());
  await launch();
  assert.equal(v.error, undefined);
  assert.equal(calls.length, 1);
});

test("a pending chat submission cannot put an error onto a different session", async () => {
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  v.page = "Chat";
  const input = v.fields.get("chat");
  input.set_value("old draft");
  input.submit({}, cx);
  assert.ok(v.pending);
  panel.adopt(v, { ...sample(), session: other });
  await cx.flush();
  assert.equal(v.error, undefined);
  assert.equal(v.pending, undefined);
  assert.equal(files.has(`${root}/request.json`), false);
});

test("a stale bridge label offers history and a deliberate new launch while waiting for reconnection", async () => {
  paneList[0].cwd = history.project;
  files.clear();
  const panel = new Panel(), cx = context();
  panel.init({}, cx);
  const v = panel.visit(bridge.location(), cx);
  await cx.flush();
  panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  assert.ok(v.offline);
  assert.deepEqual(v.history.sessions, history.sessions);
  panel.sessionKey(v, enter, cx);
  assert.equal(v.confirm, undefined);
  panel.launch(v, null, cx);
  v.due = true;
  panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  assert.equal(queries.length, 1);
  panel.sessionKey(v, enter, cx);
  await cx.flush();
  assert.deepEqual(calls, [["tab.new", { space: "s1", folder: history.project, argv: ["codeninja"] }]]);
  publish(sample());
  v.due = true;
  panel.visit(bridge.location(v.place), cx);
  await cx.flush();
  assert.ok(!v.offline && !v.history && v.fields.has("chat"));
});

test("Herdr App validates the actual panel and all populated native views in isolation", t => {
  // `check` generates editor files *in its target*. Never point it at source or a real mod.
  const home = mkdtempSync(join(process.platform === "win32" ? tmpdir() : "/var/tmp", "cn-mod-"));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  const target = join(home, "mods", "codeninja");
  mkdirSync(target, { recursive: true });
  for (const name of ["main.js", "bridge.js", "mod.json"]) copyFileSync(new URL(name, folder), join(target, name));
  const env = { PATH: process.env.PATH, HOME: home, HERDR_APP_HOME: home, HC_SESSION: `cn-mod-${process.pid}`,
    XDG_CONFIG_HOME: home, XDG_STATE_HOME: home, XDG_CACHE_HOME: home, XDG_DATA_HOME: home, XDG_RUNTIME_DIR: home };
  const check = () => spawnSync("herdr-app", ["check", target], { env, cwd: home, timeout: 15000, encoding: "utf8" });
  const initial = check();
  if (initial.error?.code === "ENOENT") return t.skip("herdr-app not installed");
  assert.equal(initial.status, 0, initial.stderr || initial.error?.message);
  copyFileSync(new URL("main.js", folder), join(target, "view.js"));
  records.push(helper("t8", "agent-1"), helper("t9", "agent-2"));
  focus.shown = "t8";
  for (const [page, width] of [["Chat", 960], ["Questions", 460], ["Review", 960], ["Sessions", 460], ["Sessions", 960]]) {
    writeFileSync(join(target, "main.js"), `import Panel from "./view.js";
      export default class Fixture extends Panel {
        init(p, cx) {
          super.init(p, cx);
          this.view = { place: ${JSON.stringify(bridge.location())}, fields: new Map() };
          const data = ${JSON.stringify(page === "Review" ? { ...reviewSample(), verification: null } : sample())};
          if ("${page}" === "Chat") data.messages = Array.from({ length: 152 }, (_, i) => ({ ...data.messages[0], id: i + 1 }));
          this.adopt(this.view, data);
          this.view.page = "${page}";
          this.width = ${width};
          if (this.width === 960 && this.view.page === "Sessions") this.view.confirm = null;
        }
        visit() { return this.view; }
        tabsEnabled() { return this.width === 960 || super.tabsEnabled(); }
        render(cx) {
          this.chatShown = this.statusShown = this.agentsShown = false;
          const view = super.render(cx);
          if (!this.chatShown || !this.statusShown || this.agentsShown !== (this.width === 960)) throw new Error("Unexpected panel controls");
          return view;
        }
        chat(...args) { this.chatShown = true; return super.chat(...args); }
        statusBar(...args) { this.statusShown = true; return super.statusBar(...args); }
        agents(...args) { this.agentsShown = true; return super.agents(...args); }
        sessions(t, v) { return super.sessions(t, v, v.place); }
      }`);
    const populated = check();
    assert.equal(populated.status, 0, `${page}: ${populated.stderr || populated.error?.message}`);
  }
});
