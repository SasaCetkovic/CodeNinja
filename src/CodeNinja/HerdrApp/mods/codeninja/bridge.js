// Local CodeNinja REPLs advertise a per-run directory, never a path or a command.
import { appHome, checking, exec, focused, home, knownAgents, panes, props, readTextFile, spaces, terminals, window, writeTextFile } from "herdr";

const terminalId = /^t[1-9][0-9bcdfghjkmnpqrstvwxyz]{0,7}$/;
const token = /^[a-f0-9]{32}$/;
const sessionId = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/;
const agentLabel = /^([a-f0-9]{32}):(agent-[1-9][0-9]{0,18})$/;
const control = /[\x00-\x1f\x7f-\x9f]/;
const text = s => typeof s === "string";
const matches = (s, re) => text(s) && re.test(s);

export function location(previous) {
  const f = focused(), local = spaces().filter(s => s.machine === null);
  const space = local.find(s => s.id === f?.space);
  if (!space || (f.terminal && !matches(f.terminal, terminalId)) || (f.shown && !matches(f.shown, terminalId))) return { live: [] };

  const tabs = new Map(local.flatMap(s => s.tabs.map(t => [t.id, `${s.name} / ${t.name}`])));
  const all = panes(), visible = new Map(all.filter(p => p.terminal && tabs.has(p.tab)).map(p => [p.terminal, p.tab]));
  const address = f.shown ?? f.terminal, chatFor = props()?.chatFor;
  // Pane props persist across machines and are *not* qualified by Herdr. A
  // pinned copy may only use its parent in the currently shown local tab.
  if (chatFor !== undefined && (!matches(chatFor, terminalId) || !space.tabs.some(t => t.id === f.tab)
      || !all.some(p => p.tab === f.tab && p.mod === "codeninja")
      || (visible.has(chatFor) && visible.get(chatFor) !== f.tab))) return { live: [] };
  const records = terminals(), live = [];
  for (const t of records) {
    // The shell, label and argv-based program can outlive the REPL's OSC report.
    if (t.state !== "live" || t.report?.app !== "codeninja") continue;
    const channel = t.labels?.["codeninja.bridge"], terminal = t.address, tab = visible.get(terminal);
    if (!matches(terminal, terminalId) || !matches(channel, token) || (!tab && terminal !== address)) continue;
    if (chatFor && (terminal !== chatFor || tab !== f.tab)) continue;
    live.push({ terminal, channel, tab, title: tabs.get(tab) ?? "Focused terminal" });
  }
  const tabPanes = all.filter(p => p.tab === f.tab && matches(p.terminal, terminalId));
  const mod = !address && all.some(p => p.pane === f.pane && p.tab === f.tab && p.mod === "codeninja");
  const prior = (mod || chatFor) && previous?.space === space.id && previous.tab === f.tab && previous.chatFor === chatFor ? previous : null;
  // terminal.show keeps the parent's pane and changes only its displayed terminal.
  // In a manual copy, follow the parent for our helpers, not for arbitrary swaps.
  const shown = f.shown && records.find(t => t.address === f.shown && t.parent === f.terminal);
  const helper = shown && matches(shown.labels?.["codeninja.agent"], agentLabel) && live.some(t => t.terminal === f.terminal && t.tab === f.tab);
  let source = chatFor ?? (helper ? f.terminal : address);
  if (mod && !chatFor) {
    // Mouse-down focuses the split before its click handler runs. Keep the
    // selected terminal (even a plain shell) if it still belongs to this tab.
    const sameTab = live.filter(t => t.tab === f.tab);
    source = tabPanes.find(p => p.terminal === prior?.source)?.terminal
      ?? (sameTab.length === 1 ? sameTab[0].terminal : null);
  }
  const target = live.find(t => t.terminal === source);
  const project = chatFor && target && prior?.target?.channel === target.channel ? prior.project : null;
  let folder, ambiguous = false;
  if (source) {
    // focused().cwd can describe an agent block or the terminal underneath a swap.
    const pane = all.find(p => p.terminal === source && tabs.has(p.tab));
    const record = records.find(t => t.address === source);
    const direct = !f.shown && f.terminal === source && (!f.pane || !f.agent || f.agent === source);
    if (!chatFor || pane) folder = pane?.cwd || record?.foreground?.cwd || (direct && f.cwd) || record?.cwd || null;
    if (chatFor) {
      // A directly launched REPL takes its pane with it on exit. Remember
      // only its folder here, never a sibling's or the enclosing space's.
      folder ||= target ? project : prior?.project || prior?.folder || null;
      ambiguous = !target && !folder;
    }
  } else {
    const dirs = [...new Set(tabPanes.map(p => p.cwd).filter(Boolean))];
    folder = dirs.includes(prior?.folder) ? prior.folder : dirs.length === 1 ? dirs[0] : null;
    ambiguous = !folder && dirs.length > 1;
    if (!dirs.length) folder = space.folder || null;
  }
  // Saved history belongs to a folder, not the shell that happened to be focused.
  const key = JSON.stringify([space.id, f.tab, chatFor, target?.terminal, target?.channel, target ? null : folder, ambiguous]);
  const parent = target && tabPanes.find(p => p.terminal === source);
  const children = [];
  if (parent) for (const t of records) {
    // Showing a terminal that already has a pane would jump to its tab instead.
    if (t.parent !== source || t.state !== "live" || t.keep !== false || !matches(t.address, terminalId) || visible.has(t.address)) continue;
    const value = t.labels?.["codeninja.agent"], match = text(value) && value.match(agentLabel);
    if (match) children.push({ group: match[1], id: match[2], terminal: t.address, state: t.status });
  }
  // Herdr only reports the swap on the focused pane. Remember it when the
  // operator clicks the chat input, but not across a change of parent.
  const selected = f.pane === parent?.pane ? f.shown : previous?.key === key ? previous.selected : null;
  // Herdr tracks Git for each pane. A sibling or the space's first pane may
  // be in a different worktree. A branch change must not reset chat drafts.
  const branch = text(parent?.branch) && !control.test(parent.branch) ? parent.branch : null;
  return { space: space.id, tab: f.tab, chatFor, source, target, live, project, folder, ambiguous, key, parent: parent?.pane, branch, children, selected };
}

export function agentTabs(place, data) {
  if (!place.parent || !matches(data.agentGroup, token)) return [];
  return place.children.filter(c => c.group === data.agentGroup)
    .sort((a, b) => Number(a.id.slice(6)) - Number(b.id.slice(6)));
}

export function current(place) {
  return !checking() && window()?.visible && place.space && location(place).key === place.key;
}

function path(place, file) {
  return `${appHome()}/codeninja-live/${place.target.channel}/${file}`;
}

export function fresh(snapshot) {
  const age = Date.now() - snapshot?.timestamp;
  return Number.isSafeInteger(snapshot?.timestamp) && age >= 0 && age < 12000;
}

function validQuestion(q) {
  return matches(q?.id, token) && text(q.agent) && text(q.text) && Array.isArray(q.options)
    && q.options.length <= 10 && q.options.every(text) && (q.reply == null || text(q.reply));
}

const decimalId = value => matches(value, /^[1-9][0-9]{0,18}$/) && (value.length < 19 || value <= "9223372036854775807");
const time = value => matches(value, /^\d\d:\d\d:\d\d$/) ? value : null;
const plain = value => text(value) && !control.test(value) ? value : null;
const verdicts = ["passed", "failed", "partial", "not_run"];

// Review is an additive, read-only projection. A damaged optional row must not
// disconnect Chat or prevent an answer to a live question.
function normalizeReview(data) {
  const history = ["closedIssues", "claimHistory", "verificationReports", "buildNotices", "reviewCounts"].some(key => key in data);
  const legacy = data.verification;
  data.verification = !history && [...verdicts, "build notice"].includes(legacy?.status) && plain(legacy.text)
    ? { status: legacy.status, text: legacy.text } : null;
  const counts = {};
  function section(key, limit, normalize) {
    const rows = Array.isArray(data[key]) ? data[key].slice(0, limit).map(normalize).filter(Boolean) : [];
    const total = data.reviewCounts?.[key];
    counts[key] = Number.isSafeInteger(total) && total >= rows.length ? total : rows.length;
    data[key] = rows;
  }
  function finding(i, closed) {
    const id = decimalId(i?.idText) ? i.idText : Number.isSafeInteger(i?.id) && i.id > 0 ? String(i.id) : null;
    if (!id || !plain(i.from) || !plain(i.text) || !(closed ? i.status === "closed" : ["open", "assigned", "ready"].includes(i.status))) return null;
    return { idText: id, from: i.from, text: i.text, status: i.status, assignee: plain(i.assignee),
      assigneeAvailable: typeof i.assigneeAvailable === "boolean" ? i.assigneeAvailable : null,
      latestUpdateId: decimalId(i.latestUpdateId) ? i.latestUpdateId : null, author: plain(i.author), time: time(i.time), evidence: plain(i.evidence) };
  }
  function report(r, notice) {
    if (!decimalId(r?.idText) || !plain(r.text) || (notice ? r.from !== "verify" || r.status !== "build notice"
        : r.from !== "main" || !verdicts.includes(r.status))) return null;
    return { idText: r.idText, text: r.text, status: r.status, from: r.from, time: time(r.time) };
  }
  section("issues", 20, i => finding(i, false));
  section("closedIssues", 20, i => finding(i, true));
  section("verificationReports", 12, r => report(r, false));
  section("buildNotices", 12, r => report(r, true));
  section("claims", 32, c => plain(c?.path) && plain(c.owner) && c);
  section("claimHistory", 20, c => {
    if (!decimalId(c?.seq) || !plain(c.path) || !["claim", "transfer", "release"].includes(c.action)) return null;
    if (c.action !== "claim" && !plain(c.previousOwner) || c.action !== "release" && !plain(c.newOwner)) return null;
    return { ...c, time: time(c.time) };
  });
  data.reviewCounts = counts;
}

const snapshotText = Symbol("snapshotText");

async function snapshot(place, previous) {
  const raw = await readTextFile(path(place, "snapshot.json"));
  // Reuse a parsed frame only after reading the same file contents. A cached
  // frame never extends freshness or satisfies a check for another terminal.
  if (previous && previous[snapshotText] === raw && fresh(previous)
      && previous.channel === place.target.channel && previous.terminal === place.target.terminal) return previous;
  const data = JSON.parse(raw);
  if (!fresh(data) || data.version !== 1 || data.channel !== place.target.channel || data.terminal !== place.target.terminal
      || !matches(data.session, sessionId) || !["working", "blocked", "idle"].includes(data.state)
      || !["agents", "messages", "sessions", "questions"].every(k => Array.isArray(data[k]) && data[k].every(v => v && typeof v === "object"))
      || !data.messages.every(m => m.id > 0 && (Number.isSafeInteger(m.id) || decimalId(m.idText) && Number(m.idText) === m.id)
        && text(m.from) && text(m.text) && (m.tag == null || text(m.tag)) && (m.time == null || time(m.time)))
      || data.questions.length > 8 || !data.questions.every(validQuestion)) throw new Error("Unavailable session");
  for (const message of data.messages) if (!Number.isSafeInteger(message.id)) message.id = message.idText;
  normalizeReview(data);
  data[snapshotText] = raw;
  return data;
}

function recentPing(value) {
  if (value === null) return false;
  if (!matches(value, /^\d{13}$/)) throw new Error("Invalid heartbeat");
  const age = Date.now() - Number(value);
  return age >= 0 && age <= 2000;
}

// Read the live snapshot last. Never ping a missing or stale directory: the
// host's writeTextFile can create parent directories, even after the REPL exits.
export async function connect(place, active, previousSession, previous) {
  if (!active() || !current(place)) return null;
  const ping = path(place, "ping"), before = await readTextFile(ping);
  const data = await snapshot(place, previous);
  if (!active() || !current(place)) return null;
  if (recentPing(before) && data.session === previousSession) return data;
  try {
    await writeTextFile(ping, String(Date.now()), before);
  } catch (error) {
    // Another visible copy can win the compare-and-replace for this snapshot.
    const winner = await readTextFile(ping);
    if (winner === before || !recentPing(winner) || Number(winner) < data.timestamp) throw error;
  }
  return data;
}

export function validate(data, question, value) {
  if (!value.trim()) return "Enter some text first.";
  if (control.test(value)) return "Use a single line without control characters.";
  // Even if every UTF-16 code unit needs escaping, the JSON stays below 32 KiB.
  const limit = question || !Number.isInteger(data.maxMessageChars) ? 4000 : Math.min(4000, data.maxMessageChars);
  if (value.length > limit) return `Too long (${value.length} characters). The limit is ${limit}.`;
  return null;
}

export async function post(place, data, question, value, active) {
  const latest = await snapshot(place);
  if (!active() || !current(place) || latest.session !== data.session || validate(latest, question, value)) return null;
  if (question && !latest.questions.some(q => q.id === question.id && q.text === question.text
    && JSON.stringify(q.options) === JSON.stringify(question.options))) return null;
  const id = Date.now().toString(36) + Math.random().toString(36).slice(2);
  const request = { version: 1, channel: data.channel, session: data.session, id, action: question ? "answer" : "chat", question: question?.id, text: value };
  // Exclusive creation: never overwrite someone else's action or retry a send.
  await writeTextFile(path(place, "request.json"), JSON.stringify(request), null);
  return id;
}

export async function response(place, id) {
  const result = JSON.parse(await readTextFile(path(place, "response.json")));
  return result?.id === id && (result.error === null || text(result.error)) ? result : null;
}

const absolute = path => matches(path, /^(?:\/|[a-zA-Z]:[\\/])/) && !control.test(path);

// The live bridge disappears on exit. Ask the CLI for file names and dates, not
// transcripts. Use a fixed command, never run the configurable interactive launcher.
export async function savedSessions(place) {
  if (!place.space || !absolute(place.folder) || !current(place)) return null;
  const args = ["integration", "sessions", "herdr-app", "--", place.folder];
  // The desktop app can have a shorter PATH than the terminal's login shell.
  const dir = home(), candidates = ["codeninja"];
  if (absolute(dir)) {
    if (dir.startsWith("/")) candidates.push(`${dir}/.dotnet/tools/codeninja`, `${dir}/.local/bin/codeninja`, `${dir}/.local/bin/CodeNinja`);
    else candidates.push(`${dir}\\.dotnet\\tools\\codeninja.exe`);
  }
  let result;
  for (const command of candidates) {
    if (!current(place)) return null;
    try {
      result = await exec(command, args, { timeout: 5000 });
      break;
    } catch (error) {
      // Herdr's local spawn error. Don't retry a timed-out or failed CLI.
      if (!String(error).includes(`cannot run ${command}:`)) throw error;
    }
  }
  if (!current(place)) return null;
  if (result?.code !== 0) throw new Error("History unavailable");
  const data = JSON.parse(result.stdout);
  if (data?.version !== 1 || typeof data.trusted !== "boolean" || !absolute(data.project) || !Array.isArray(data.sessions)
      || data.sessions.length > 10 || !data.sessions.every(s => matches(s?.id, sessionId) && text(s.modified)))
    throw new Error("Invalid session history");
  return { project: data.project, trusted: data.trusted, sessions: data.trusted ? data.sessions : [] };
}

export function canLaunch(data, id) {
  return absolute(data?.project) && (id === null || (matches(id, sessionId) && id !== data.session && data.sessions.some(s => s.id === id)));
}

// Use the same local launcher as Herdr's + menu. Never take launch options from the
// snapshot or apply a new session's mode override to a saved conversation.
export class LauncherError extends Error {}

async function newSessionArgs() {
  const programs = await knownAgents().catch(() => { throw new LauncherError("Herdr could not check installed programs. Check your login shell and try again."); });
  const program = programs.find(p => p.key === "codeninja");
  if (!program) return ["codeninja"];
  if (!program.run?.length || (!program.installed && /\s/.test(program.run[0]) && !absolute(program.run[0])))
    throw new LauncherError("Check programs.json: put the executable and each argument in separate run entries.");
  if (!program.installed) throw new LauncherError("CodeNinja launcher not found. Check the executable and your shell's PATH.");
  return program.run;
}

export async function launchArgs(place, data, id) {
  if (!current(place) || (place.ambiguous && !data?.session)) return null;
  const argv = id === null ? await newSessionArgs() : ["codeninja", "--resume", id];
  // A reused terminal can still have an old label even when the new REPL has no panel.
  const live = place.target && data?.session;
  if (!live && id === null) return absolute(place.folder) ? { space: place.space, folder: place.folder, argv } : { space: place.space, argv };
  if (!canLaunch(data, id)) return null;
  const latest = live ? await snapshot(place) : await savedSessions(place);
  if (!latest || latest.session !== data.session || latest.project !== data.project || !canLaunch(latest, id)) return null;
  return { space: place.space, folder: latest.project, argv };
}
