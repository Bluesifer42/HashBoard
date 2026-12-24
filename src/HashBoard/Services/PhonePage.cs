namespace HashBoard.Services;

/// <summary>The phone dashboard page: one file, no outside scripts or fonts. Text is always set with textContent.</summary>
public static class PhonePage
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="theme-color" content="#0E1116">
<meta name="apple-mobile-web-app-capable" content="yes">
<link rel="manifest" href="/manifest.webmanifest">
<link rel="icon" href="/icon-192.png">
<link rel="apple-touch-icon" href="/apple-touch-icon.png">
<title>HashBoard</title>
<style>
:root { --bg:#0E1116; --surface:#161B22; --surface2:#1E242D; --border:#2A313C; --text:#E6EAF0; --muted:#8A94A6;
        --accent:#3DDC97; --ink:#06281B; --soft:#173A2D; --warn:#F2B84B; --danger:#F2616B; }
* { box-sizing:border-box; }
body { margin:0; background:var(--bg); color:var(--text); font:15px/1.4 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
       padding:16px 16px calc(24px + env(safe-area-inset-bottom)); -webkit-text-size-adjust:100%; }
header { display:flex; align-items:baseline; gap:10px; margin:4px 0 14px; }
header b { font-size:20px; } header .hash { color:var(--accent); font:700 20px Consolas, monospace; }
.muted { color:var(--muted); font-size:13px; }
.card { background:var(--surface); border:1px solid var(--border); border-radius:12px; padding:14px; margin-bottom:12px; }
h2 { font-size:12px; letter-spacing:.08em; color:var(--muted); margin:0 0 10px; font-weight:600; }
.big { font-size:22px; font-weight:600; }
.row { display:flex; align-items:center; gap:10px; padding:10px 0; border-top:1px solid var(--border); }
.row:first-of-type { border-top:none; }
.grow { flex:1; min-width:0; }
.name { font-weight:600; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.dot { width:10px; height:10px; border-radius:5px; background:var(--border); flex:none; }
.dot.ok { background:var(--accent); } .dot.warn { background:var(--warn); } .dot.bad { background:var(--danger); }
button { font:inherit; font-size:14px; color:var(--text); background:var(--surface2); border:1px solid var(--border); border-radius:9px;
         padding:9px 13px; min-height:40px; }
button.primary { background:var(--accent); color:var(--ink); border-color:var(--accent); font-weight:600; }
button:disabled { opacity:.5; }
a.open { font-size:14px; color:var(--text); background:var(--surface2); border:1px solid var(--border); border-radius:9px;
         padding:9px 13px; min-height:20px; text-decoration:none; display:inline-block; line-height:20px; }
.actions { display:flex; gap:8px; flex-wrap:wrap; margin-top:12px; align-items:center; }
input { font:inherit; color:var(--text); background:#0B0E12; border:1px solid var(--border); border-radius:9px; padding:9px 10px; min-height:40px; width:96px; }
input.wide { width:100%; }
.group { font-size:11px; letter-spacing:.08em; color:var(--muted); margin:12px 0 2px; }
.badge { display:inline-block; font-size:12px; padding:1px 8px; border-radius:9px; background:var(--soft); color:var(--accent); margin-left:6px; }
.badge.warn { background:rgba(242,184,75,.15); color:var(--warn); }
#toast { position:fixed; left:16px; right:16px; bottom:calc(16px + env(safe-area-inset-bottom)); background:var(--surface2); border:1px solid var(--accent);
         border-radius:10px; padding:12px 14px; display:none; }
#toast.bad { border-color:var(--danger); }
.hidden { display:none; }
.todo { border-top:1px solid var(--border); }
.todo:first-child { border-top:none; }
.todo .head { display:flex; align-items:flex-start; gap:10px; padding:11px 0; cursor:pointer; -webkit-tap-highlight-color:transparent; }
.todo .t { display:-webkit-box; -webkit-line-clamp:2; -webkit-box-orient:vertical; overflow:hidden; }
.todo.open .t { display:block; }
.chev { flex:none; width:16px; text-align:center; color:var(--muted); font-size:22px; line-height:20px; transition:transform .15s; }
.todo.open .chev { transform:rotate(90deg); color:var(--accent); }
.detail { display:none; margin:0 0 12px; padding:12px; background:var(--surface2); border-radius:10px; }
.todo.open .detail { display:block; }
.detail .why { font-size:14px; }
.detail ol { margin:4px 0 0; padding-left:22px; } .detail li { margin:6px 0; }
.sub { font-size:11px; letter-spacing:.08em; color:var(--muted); margin:12px 0 2px; }
.kv { display:grid; grid-template-columns:auto 1fr; gap:4px 12px; margin-top:12px; font-size:13px; }
.kv .k { color:var(--muted); }
.bar { height:6px; background:var(--surface2); border-radius:3px; overflow:hidden; margin-top:7px; }
.bar > i { display:block; height:100%; background:var(--accent); }
.task { padding:10px 0; border-top:1px solid var(--border); } .task:first-child { border-top:none; }
.task .top { display:flex; align-items:center; gap:10px; }
.task .pct { font-variant-numeric:tabular-nums; color:var(--accent); font-weight:600; }
.task.failed .pct { color:var(--danger); }
#screenView { position:fixed; inset:0; background:#000; z-index:10; display:flex; flex-direction:column; }
#screenView.hidden { display:none; }
#screenBar { display:flex; gap:6px; align-items:center; flex-wrap:wrap; padding:calc(8px + env(safe-area-inset-top)) 8px 8px; background:var(--surface); border-bottom:1px solid var(--border); }
#screenBar button, #screenBar select { min-height:36px; padding:6px 10px; font-size:13px; }
#screenBar select { font:inherit; font-size:13px; color:var(--text); background:var(--surface2); border:1px solid var(--border); border-radius:9px; }
#screenInfo { font-size:12px; color:var(--muted); padding:4px 8px; background:var(--surface); }
#screenWrap { flex:1; overflow:auto; -webkit-overflow-scrolling:touch; position:relative; }
#screenBox { position:relative; width:100%; }
#screenImg { display:block; width:100%; height:auto; user-select:none; -webkit-user-select:none; -webkit-touch-callout:none; }
#screenMark { position:absolute; width:34px; height:34px; margin:-17px 0 0 -17px; border:3px solid #F2616B; border-radius:50%;
              box-shadow:0 0 0 2px #000; pointer-events:none; display:none; }
#screenMark::after { content:""; position:absolute; left:50%; top:50%; width:4px; height:4px; margin:-2px 0 0 -2px; background:#F2616B; border-radius:2px; }
#screenConfirm { display:none; gap:8px; padding:10px 8px calc(10px + env(safe-area-inset-bottom)); background:var(--surface); border-top:1px solid var(--border); align-items:center; }
#screenConfirm.on { display:flex; }
#screenType { display:none; padding:10px 8px calc(10px + env(safe-area-inset-bottom)); background:var(--surface); border-top:1px solid var(--border); }
#screenType.on { display:block; }
#screenCard.wait { border-color:var(--warn); }
.ask { padding:10px 0; border-top:1px solid var(--border); } .ask:first-child { border-top:none; padding-top:0; }
.ask .t { font-weight:600; margin-bottom:6px; }
#screenFor { font-size:13px; padding:6px 8px; background:rgba(242,184,75,.15); color:var(--warn); display:none; }
</style>
</head>
<body>
<header><span class="hash">#</span><b>HashBoard</b><span id="pc" class="muted"></span></header>

<section id="pair" class="card hidden">
  <h2>PAIR THIS PHONE</h2>
  <p class="muted">Give this phone a name so you can tell it apart in HashBoard's settings.</p>
  <input id="phoneName" class="wide" maxlength="40" value="My phone">
  <div class="actions"><button class="primary" id="pairBtn">Pair this phone</button></div>
</section>

<section id="unpaired" class="card hidden">
  <h2>NOT PAIRED</h2>
  <p>This phone can't use HashBoard yet.</p>
  <p class="muted">On the PC, open HashBoard, go to Settings, Phone, press "Pair a phone", and scan the code with this phone's camera.</p>
</section>

<main id="dash" class="hidden">
  <section class="card hidden" id="screenCard">
    <h2 id="screenTitle">SCREEN</h2>
    <div id="clickList"></div>
    <div class="muted" id="screenHint">See the PC's screen and tap a button on it, e.g. a "Sign in" Chrome has already filled in.</div>
    <div class="actions"><button id="screenOpen">Show the screen</button></div>
  </section>
  <section class="card hidden" id="tasksCard">
    <h2>RUNNING NOW</h2>
    <div id="tasks"></div>
  </section>

  <section class="card hidden" id="vpnCard">
    <h2>VPN</h2>
    <div class="big" id="vpnState"></div>
    <div class="muted" id="vpnDetail"></div>
  </section>

  <section class="card">
    <h2>JIGGLER</h2>
    <div class="big" id="jigState"></div>
    <div class="muted" id="jigDetail"></div>
    <div class="actions" id="jigActions">
      <button class="primary" id="jigStart">Start</button>
      <span class="muted">until</span><input id="jigUntil" type="time">
      <button id="jigUntilBtn">Set</button>
      <button id="jigNight"></button>
      <button id="jigStop">Stop</button>
    </div>
  </section>

  <section class="card">
    <h2>FOR YOU</h2>
    <div id="todos"></div>
  </section>

  <section class="card">
    <h2>PROJECTS</h2>
    <div id="projects"></div>
  </section>

  <section class="card">
    <h2>HASHBOARD AGENT</h2>
    <div id="agentStatus"></div>
    <div id="agentRecent"></div>
    <div class="actions">
      <button id="agentPing">Ping</button>
      <button id="agentOpen">Open on the PC</button>
    </div>
  </section>

  <section class="card">
    <h2>SERVICES</h2>
    <div id="paused" class="muted hidden"></div>
    <div id="services"></div>
  </section>
  <p class="muted" id="updated"></p>
</main>

<div id="toast"></div>

<div id="screenView" class="hidden">
  <div id="screenBar">
    <button id="screenClose">Close</button>
    <button id="screenRefresh">Refresh</button>
    <select id="screenPick"></select>
    <button id="screenZoom">Zoom 2x</button>
    <button id="screenNight" class="primary hidden">Night mode off</button>
    <button id="screenTypeBtn">Type</button>
  </div>
  <div id="screenFor"></div>
  <div id="screenInfo"></div>
  <div id="screenWrap"><div id="screenBox"><img id="screenImg" alt=""><div id="screenMark"></div></div></div>
  <div id="screenType">
    <div class="muted">First tap the box on the picture and press Click, so the cursor is in it. What you type goes straight to the PC and isn't kept anywhere. Clear box empties the box the cursor is in.</div>
    <form id="typeForm" autocomplete="on" onsubmit="return false">
      <input id="typeText" class="wide" type="password" autocomplete="current-password" autocapitalize="off" spellcheck="false" placeholder="Type or fill from your password manager">
      <div class="actions">
        <label class="muted"><input id="typeWipe" type="checkbox" style="width:auto;min-height:0"> Clear the box first</label>
        <label class="muted"><input id="typeEnter" type="checkbox" style="width:auto;min-height:0"> Press Enter after</label>
      </div>
      <div class="actions">
        <button type="button" id="typeWipeNow">Clear box</button>
        <span class="grow"></span>
        <button type="button" id="typeShow">Show</button>
        <button type="button" id="typeCancel">Cancel</button>
        <button type="button" class="primary" id="typeSend">Type it</button>
      </div>
    </form>
  </div>
  <div id="screenConfirm">
    <div class="grow muted">Click at the red circle?</div>
    <button id="screenNo">Cancel</button>
    <button id="screenRight">Right-click</button>
    <button class="primary" id="screenYes">Click</button>
  </div>
</div>

<script>
"use strict";
const $ = id => document.getElementById(id);
const KEY = "hashboard-key";
let key = null, state = null, timer = null;
const openTodos = new Set();   // checklist items you opened stay open when the page refreshes
try { key = localStorage.getItem(KEY); } catch (e) {}

function show(id) { for (const s of ["pair", "unpaired", "dash"]) $(s).classList.toggle("hidden", s !== id); }
function el(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }

let toastTimer = null;
function toast(text, bad) {
  const t = $("toast"); t.textContent = text; t.className = bad ? "bad" : ""; t.style.display = "block";
  clearTimeout(toastTimer); toastTimer = setTimeout(() => t.style.display = "none", 4000);
}

async function api(path, body, signal) {
  const res = await fetch(path, { method: body ? "POST" : "GET", cache: "no-store", signal,
    headers: Object.assign({ "Content-Type": "application/json" }, key ? { "Authorization": "Bearer " + key } : {}),
    body: body ? JSON.stringify(body) : undefined });
  let data = {}; try { data = await res.json(); } catch (e) {}
  if (res.status === 401) { try { localStorage.removeItem(KEY); } catch (e) {} key = null; show("unpaired"); throw new Error(data.error || "Not paired"); }
  if (!res.ok) { const err = new Error(data.error || ("Error " + res.status)); err.status = res.status; throw err; }
  return data;
}

async function refresh() {
  if (!key) return;
  try { state = await api("/api/state"); render(); }
  catch (e) { if (key) $("updated").textContent = "Can't reach the PC right now (is it awake?). " + e.message; }
}

function render() {
  const s = state; show("dash");
  $("pc").textContent = s.pc;
  $("screenCard").classList.toggle("hidden", !s.screenControl);
  const asks = s.asks || [];
  $("screenCard").classList.toggle("wait", asks.length > 0);
  $("screenTitle").textContent = asks.length ? "NEEDS YOUR CLICK" : "SCREEN";
  $("screenHint").classList.toggle("hidden", asks.length > 0);
  $("screenOpen").classList.toggle("hidden", asks.length > 0);
  const cl = $("clickList"); cl.replaceChildren();
  for (const t of asks) {
    const r = el("div", "ask"); r.append(el("div", "t", t.text), el("div", "muted", [t.window ? "window: " + t.window : "", t.project, "asked by an " + t.by, t.age].filter(Boolean).join(" · ")));
    const a = el("div", "actions");
    a.append(button("Show it", () => screenShow(t), false, true), button("Not needed", () => askDismiss(t)));
    r.append(a); cl.append(r);
  }
  // An agent put a window here for you: open it straight away (once each), so the screen is in front of you.
  const fresh = asks.find(t => !seenAsks.has(t.id));
  for (const t of asks) seenAsks.add(t.id);
  if (fresh && !scr.open && !document.hidden) screenShow(fresh);
  document.title = asks.length ? "(" + asks.length + ") HashBoard" : "HashBoard";
  try { if (navigator.setAppBadge) { asks.length ? navigator.setAppBadge(asks.length) : navigator.clearAppBadge(); } } catch (e) {}
  $("updated").textContent = "Updated " + s.at + " · HashBoard " + s.version;
  const v = s.vpn;
  $("vpnCard").classList.toggle("hidden", !v || v.provider === "none");
  if (v) {
    $("vpnState").textContent = v.state;
    $("vpnDetail").textContent = [v.problem, v.note, v.allowance, v.users.length ? "Used by " + v.users.join(", ") : ""].filter(x => x).join(" · ");
  }
  const j = s.jiggler;
  $("jigState").textContent = j.running ? "Keeping the PC awake" : "Off";
  $("jigDetail").textContent = j.running ? ("Until " + j.until + " (" + j.left + " left)" + (j.night ? " · night mode" : "") + (j.byAgent ? " · started by an agent" : "")
      + (j.blocked ? " · nudges blocked while " + j.blocked + " (running as administrator) is in front; still kept awake" : ""))
    : (j.guard ? "Not jiggling, but the busy guard is keeping it awake: " + j.guard + "." : "The PC sleeps on its normal timer.");
  $("jigStart").classList.toggle("hidden", j.running);
  $("jigStop").classList.toggle("hidden", !j.running);
  $("jigNight").classList.toggle("hidden", !j.running);
  $("jigNight").textContent = j.night ? "Night mode off" : "Night mode on";
  $("jigUntilBtn").textContent = j.running ? "Change" : "Start";

  // Running now: downloads and other jobs on the PC, with how far along they are (and ones that just finished)
  const tasks = s.tasks || [];
  $("tasksCard").classList.toggle("hidden", !tasks.length);
  const tl = $("tasks"); tl.replaceChildren();
  for (const t of tasks) {
    const row = el("div", "task" + (t.failed ? " failed" : ""));
    const top = el("div", "top");
    top.append(el("span", "dot " + (t.failed ? "bad" : t.running ? "ok" : "")));
    const g = el("div", "grow"); g.append(el("div", "name", t.source + " · " + t.name)); top.append(g);
    if (t.pct != null && t.running) top.append(el("span", "pct", t.pct + "%"));
    row.append(top);
    if (t.pct != null && t.running) { const b = el("div", "bar"); const i = el("i"); i.style.width = Math.max(0, Math.min(100, t.pct)) + "%"; b.append(i); row.append(b); }
    if (t.detail) row.append(el("div", "muted", t.detail));
    tl.append(row);
  }

  const projects = $("projects"); projects.replaceChildren();
  if (!(s.projects || []).length) projects.append(el("div", "muted", "No projects yet. Add them on the PC's Projects page."));
  for (const p of (s.projects || [])) {
    const r = el("div", "row"); const g = el("div", "grow");
    const name = el("div", "name", (p.focus ? "★ " : "") + p.name);
    if (p.quietDays > 0) name.append(el("span", "badge warn", "quiet " + p.quietDays + " d"));
    else if (p.open > 0) name.append(el("span", "badge", p.open + " for you"));
    g.append(name, el("div", "muted", p.state + " · " + (p.next || "no next step")));
    r.append(g, button("Wake", () => agent({ action: "wake", project: p.name })));
    projects.append(r);
  }

  const a = s.agent || {};
  $("agentStatus").textContent = a.status || "";
  $("agentStatus").className = a.listening ? "" : "muted";
  const recent = $("agentRecent"); recent.replaceChildren();
  for (const q of (a.recent || [])) recent.append(el("div", "muted", q.what + ": " + q.state + " · " + q.age));
  $("agentOpen").classList.toggle("hidden", !a.registered);

  // Tap an item to open it and read what it needs before you're back (Help me is on the PC: it's for when you're there).
  const todos = $("todos"); todos.replaceChildren();
  if (!s.todos.length) todos.append(el("div", "muted", "Nothing needs you at the laptop."));
  for (const t of s.todos) {
    const isOpen = openTodos.has(t.id);
    const item = el("div", "todo" + (isOpen ? " open" : ""));
    const head = el("div", "head"); head.setAttribute("role", "button"); head.tabIndex = 0;
    head.setAttribute("aria-expanded", isOpen ? "true" : "false");
    const g = el("div", "grow");
    g.append(el("div", "t", t.text), el("div", "muted", [t.why, t.project, t.age].filter(Boolean).join(" · ")));
    head.append(g, el("span", "chev", "›"));
    const d = el("div", "detail");
    d.append(el("div", "why", t.whyLong || ""));
    const steps = t.steps || [];
    if (steps.length > 1) {
      d.append(el("div", "sub", "STEPS"));
      const ol = el("ol"); for (const x of steps) ol.append(el("li", null, x)); d.append(ol);
    } else if (steps.length === 1) {
      d.append(el("div", "sub", "WHAT TO DO"), el("div", null, steps[0]));
    } else {
      d.append(el("div", "sub", "STEPS"), el("div", "muted", "None were written for this one, so the line above is all there is."));
    }
    const kv = el("div", "kv");
    for (const [k, v] of [["Project", t.project || "none"], ["Added by", t.addedBy || ""], ["Added", (t.added || "") + " (" + t.age + ")"], ["Id", t.id]])
      kv.append(el("span", "k", k), el("span", null, v));
    d.append(kv);
    const toggle = () => {
      const on = !item.classList.contains("open");
      item.classList.toggle("open", on); head.setAttribute("aria-expanded", on ? "true" : "false");
      if (on) openTodos.add(t.id); else openTodos.delete(t.id);
    };
    head.addEventListener("click", toggle);
    head.addEventListener("keydown", e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); toggle(); } });
    item.append(head, d);
    todos.append(item);
  }

  $("paused").classList.toggle("hidden", !s.pausedUntil);
  $("paused").textContent = s.pausedUntil ? "Services are paused " + s.pausedUntil + " (resume them on the PC)." : "";
  const list = $("services"); list.replaceChildren();
  if (!s.services.length) list.append(el("div", "muted", "No services set up."));
  let group = null;
  for (const v of s.services) {
    if (v.group !== group) { group = v.group; if (group) list.append(el("div", "group", group.toUpperCase())); }
    const r = el("div", "row"); r.append(el("span", "dot " + v.light));
    const g = el("div", "grow"); g.append(el("div", "name", v.name), el("div", "muted", v.paused ? "paused" : (v.state + (v.detail ? " · " + v.detail : ""))));
    r.append(g);
    if (v.port && v.up) {
      // Its own page, over HTTPS on this same PC's tailnet name (never the open internet).
      const a = el("a", "open", "Open"); a.href = "https://" + location.hostname + ":" + v.port + "/"; a.target = "_blank"; a.rel = "noopener";
      r.append(a);
    }
    if (v.up || v.busy) {
      r.append(button("Restart", () => service(v, "restart"), v.busy), button("Stop", () => service(v, "stop"), v.busy));
    } else {
      r.append(button("Start", () => service(v, "start"), false, true));
    }
    list.append(r);
  }
}

function button(text, fn, disabled, primary) {
  const b = el("button", primary ? "primary" : null, text); b.disabled = !!disabled;
  b.addEventListener("click", async () => { b.disabled = true; try { await fn(); } finally { b.disabled = false; } });
  return b;
}

async function service(v, action) {
  if (action !== "start") {
    const q = (action === "stop" ? "Stop " : "Restart ") + v.name + "?" + (v.caution ? "\n\nCaution: " + v.caution : "");
    if (!confirm(q)) return;
  }
  try { const r = await api("/api/service", { name: v.name, action, confirmed: action !== "start" }); toast(r.message); }
  catch (e) { toast(e.message, true); }
  setTimeout(refresh, 800);
}

async function agent(body) {
  try { const r = await api("/api/agent", body); toast(r.message); } catch (e) { toast(e.message, true); }
  setTimeout(refresh, 800);
}
$("agentPing").addEventListener("click", () => agent({ action: "ping" }));
$("agentOpen").addEventListener("click", () => agent({ action: "open" }));

async function jiggle(body) {
  try { const r = await api("/api/jiggle", body); toast(r.message); } catch (e) { toast(e.message, true); }
  refresh();
}

$("jigStart").addEventListener("click", () => jiggle({ action: "start" }));
$("jigUntilBtn").addEventListener("click", () => {
  const until = $("jigUntil").value;
  if (!until) { toast("Pick a time first.", true); return; }
  jiggle({ action: "start", until });
});
$("jigStop").addEventListener("click", () => { if (confirm("Stop keeping the PC awake? It will sleep on its normal timer.")) jiggle({ action: "stop" }); });
$("jigNight").addEventListener("click", () => jiggle({ action: "mode", mode: state && state.jiggler.night ? "normal" : "night" }));

// ---- see the screen and tap: a picture of the PC's screen; tap a spot, check the red circle, press Click
// screen: the one you chose; shown: the one in the picture (they differ while a new one is on its way);
// load: the request for a picture that is under way.
const scr = { open: false, screen: 0, shown: null, zoom: 1, tap: null, timer: null, load: null, todo: null };
const seenAsks = new Set();
async function askDismiss(t) {
  try { const r = await api("/api/ask-dismiss", { ask: t.id }); toast(r.message); } catch (e) { toast(e.message, true); }
  refresh();
}
// now: you asked for it (another screen, Refresh), so it replaces a picture that is still on its way. Without it, one
// request at a time. An answer that was replaced is dropped, so it can't put back the screen you just left.
async function screenLoad(now) {
  if (!scr.open || (scr.load && now !== true)) return;
  if (scr.load) scr.load.abort();
  const load = scr.load = new AbortController();
  const slow = setTimeout(() => load.abort(), 15000);   // a request lost on a bad signal mustn't hold up the next one
  try {
    const r = await api("/api/screen", { screen: scr.screen, ask: scr.todo ? scr.todo.id : "" }, load.signal);
    if (scr.load !== load) return;
    scr.screen = scr.shown = r.screen;
    $("screenImg").src = r.img; $("screenImg").style.opacity = "";
    // The list is only touched when it has changed: rebuilding it while it is open on the phone loses your choice.
    const pick = $("screenPick"), names = JSON.stringify(r.screens);
    if (pick.dataset.names !== names) {
      pick.textContent = ""; pick.dataset.names = names;
      for (const x of r.screens) { const o = el("option", null, x.name); o.value = x.index; pick.append(o); }
    }
    if (pick.value !== String(r.screen)) pick.value = String(r.screen);
    pick.classList.toggle("hidden", r.screens.length < 2 || r.window);
    $("screenNight").classList.toggle("hidden", !r.night);
    $("screenInfo").textContent = (r.blocked ? r.blocked + " (administrator) is in front; Windows won't let HashBoard click on it. " : "")
      + (r.night ? "Night mode is covering the screen: press Night mode off first. " : "")
      + (r.note ? r.note + " " : "") + "Picture from " + r.at + ". Tap where to click.";
  } catch (e) {
    if (scr.load === load) $("screenInfo").textContent = load.signal.aborted ? "The PC was too slow to answer. Trying again..." : e.message;
  }
  finally { clearTimeout(slow); if (scr.load === load) scr.load = null; }
}
function screenMark() {
  const m = $("screenMark");
  if (!scr.tap) { m.style.display = "none"; $("screenConfirm").classList.remove("on"); return; }
  m.style.left = (scr.tap.x * 100) + "%"; m.style.top = (scr.tap.y * 100) + "%"; m.style.display = "block";
  $("screenConfirm").classList.add("on");
}
function screenTimer() {
  clearInterval(scr.timer);
  scr.timer = setInterval(() => { if (scr.open && !scr.tap && !document.hidden) screenLoad(); }, 3000);
}
function screenShow(todo) {
  scr.todo = todo || null;
  $("screenFor").textContent = todo ? "For: " + todo.text : "";
  $("screenFor").style.display = todo ? "block" : "none";
  scr.open = true; scr.shown = null; scr.tap = null; screenMark();
  $("screenView").classList.remove("hidden"); document.body.style.overflow = "hidden";
  $("screenInfo").textContent = "Getting the picture...";
  screenLoad(true); screenTimer();
}
$("screenOpen").addEventListener("click", () => screenShow(null));
function typeClear() { $("typeText").value = ""; $("typeText").type = "password"; $("typeShow").textContent = "Show"; $("typeWipe").checked = false; }
$("screenTypeBtn").addEventListener("click", () => { $("screenType").classList.toggle("on"); if ($("screenType").classList.contains("on")) $("typeText").focus(); else typeClear(); });
$("typeShow").addEventListener("click", () => { const t = $("typeText"); t.type = t.type === "password" ? "text" : "password"; $("typeShow").textContent = t.type === "password" ? "Show" : "Hide"; });
$("typeCancel").addEventListener("click", () => { typeClear(); $("screenType").classList.remove("on"); });
$("typeWipeNow").addEventListener("click", async () => {
  $("typeWipeNow").disabled = true;
  try { const r = await api("/api/type", { text: "", clear: true, ask: scr.todo ? scr.todo.id : "" }); toast(r.message); }
  catch (e) { toast(e.message, true); }
  finally { $("typeWipeNow").disabled = false; setTimeout(screenLoad, 700); }
});
$("typeSend").addEventListener("click", async () => {
  const text = $("typeText").value, enter = $("typeEnter").checked, clear = $("typeWipe").checked;
  if (!text && !enter && !clear) { toast("Type something first.", true); return; }
  $("typeSend").disabled = true;
  try { const r = await api("/api/type", { text, enter, clear, ask: scr.todo ? scr.todo.id : "" }); toast(r.message); typeClear(); $("screenType").classList.remove("on"); }
  catch (e) { toast(e.message, true); }
  finally { $("typeSend").disabled = false; setTimeout(screenLoad, 900); }
});
$("screenNight").addEventListener("click", async () => {
  try { const r = await api("/api/jiggle", { action: "mode", mode: "normal" }); toast(r.message); } catch (e) { toast(e.message, true); }
  setTimeout(screenLoad, 1200);
});
function screenHide() {
  typeClear(); $("screenType").classList.remove("on");
  scr.open = false; scr.tap = null; scr.todo = null; clearInterval(scr.timer);
  if (scr.load) { const l = scr.load; scr.load = null; l.abort(); }
  $("screenView").classList.add("hidden"); document.body.style.overflow = ""; $("screenImg").removeAttribute("src");
}
$("screenClose").addEventListener("click", () => { screenHide(); refresh(); });
$("screenRefresh").addEventListener("click", () => { scr.tap = null; screenMark(); screenLoad(true); });
$("screenPick").addEventListener("change", e => {
  scr.screen = +e.target.value; scr.tap = null; screenMark();
  $("screenImg").style.opacity = ".35"; $("screenInfo").textContent = "Switching to " + e.target.selectedOptions[0].textContent + "...";
  screenLoad(true); screenTimer();
});
$("screenZoom").addEventListener("click", () => {
  scr.zoom = scr.zoom === 1 ? 2 : scr.zoom === 2 ? 3 : 1;
  $("screenBox").style.width = (scr.zoom * 100) + "%";
  $("screenZoom").textContent = scr.zoom === 3 ? "Fit" : "Zoom " + (scr.zoom + 1) + "x";
});
$("screenImg").addEventListener("click", e => {
  const img = $("screenImg"); if (!img.clientWidth || scr.shown !== scr.screen) return;   // still the picture of the other screen
  scr.tap = { x: e.offsetX / img.clientWidth, y: e.offsetY / img.clientHeight };
  screenMark();
});
$("screenNo").addEventListener("click", () => { scr.tap = null; screenMark(); });
async function screenClick(button) {
  if (!scr.tap) return;
  const t = scr.tap; $("screenYes").disabled = $("screenRight").disabled = true;
  let done = false;
  try {
    const r = await api("/api/click", { screen: scr.screen, x: t.x, y: t.y, button, ask: scr.todo ? scr.todo.id : "" });
    toast(r.message); done = !!r.done;
  }
  catch (e) { toast(e.message, true); }
  finally { $("screenYes").disabled = $("screenRight").disabled = false; scr.tap = null; screenMark(); }
  // An agent's request is done once you click; keep watching the same window to see it worked.
  if (done) { $("screenFor").textContent = "Done: " + scr.todo.text + " (Close when you've seen it worked)"; refresh(); }
  setTimeout(screenLoad, 900);
}
$("screenYes").addEventListener("click", () => screenClick("left"));
$("screenRight").addEventListener("click", () => screenClick("right"));

$("pairBtn").addEventListener("click", async () => {
  const code = location.hash.replace("#", "").trim();
  try {
    const r = await api("/api/pair", { code, name: $("phoneName").value });
    key = r.key; try { localStorage.setItem(KEY, key); } catch (e) {}
    history.replaceState(null, "", "/");
    toast("Paired as " + r.name + ". Add this page to your home screen to keep it handy.");
    refresh();
  } catch (e) { toast(e.message, true); }
});

function start() {
  const code = location.hash.replace("#", "").trim();
  if (code && location.pathname === "/pair") { show("pair"); return; }
  if (!key) { show("unpaired"); return; }
  refresh();
}
document.addEventListener("visibilitychange", () => { if (!document.hidden) refresh(); });
timer = setInterval(() => { if (!document.hidden) refresh(); }, 10000);
start();
</script>
</body>
</html>
""";

    /// <summary>
    /// The private page for saving the built-in agent's API key from a paired phone. The key goes straight to HashBoard
    /// on the PC (encrypted there); this page keeps nothing and never shows it back.
    /// </summary>
    public const string AgentKeyHtml = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="theme-color" content="#0E1116">
<meta name="referrer" content="no-referrer">
<title>HashBoard - agent key</title>
<style>
:root { --bg:#0E1116; --surface:#161B22; --surface2:#1E242D; --border:#2A313C; --text:#E6EAF0; --muted:#8A94A6;
        --accent:#3DDC97; --ink:#06281B; --danger:#F2616B; }
* { box-sizing:border-box; }
body { margin:0; background:var(--bg); color:var(--text); font:15px/1.45 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; padding:16px; }
header { display:flex; align-items:baseline; gap:10px; margin:4px 0 14px; }
header b { font-size:20px; } header .hash { color:var(--accent); font:700 20px Consolas, monospace; }
.card { background:var(--surface); border:1px solid var(--border); border-radius:12px; padding:14px; margin-bottom:12px; }
h2 { font-size:12px; letter-spacing:.08em; color:var(--muted); margin:0 0 10px; font-weight:600; }
.muted { color:var(--muted); font-size:13px; }
label { display:block; font-size:13px; color:var(--muted); margin:12px 0 4px; }
input { font:inherit; color:var(--text); background:#0B0E12; border:1px solid var(--border); border-radius:9px; padding:10px; width:100%; min-height:44px; }
button { font:inherit; font-weight:600; color:var(--ink); background:var(--accent); border:0; border-radius:9px; padding:11px 16px; margin-top:14px; min-height:44px; }
button:disabled { opacity:.5; }
#result { margin-top:12px; }
#result.bad { color:var(--danger); }
a { color:var(--accent); }
.hidden { display:none; }
</style>
</head>
<body>
<header><span class="hash">#</span><b>HashBoard</b><span class="muted">agent key</span></header>
<section class="card" id="form">
  <h2>ANTHROPIC KEY</h2>
  <p class="muted">Paste the API key you made in the Anthropic console. It goes straight to HashBoard on your PC and is kept there encrypted. It isn't kept on this phone, and it is never shown again or sent to anyone else.</p>
  <label for="key">API key</label>
  <input id="key" type="password" autocomplete="off" autocapitalize="off" spellcheck="false" placeholder="sk-ant-...">
  <label for="expires">Expires on (optional)</label>
  <input id="expires" type="date">
  <button id="save">Save key</button>
  <div id="result"></div>
</section>
<section class="card hidden" id="unpaired">
  <h2>NOT PAIRED</h2>
  <p>This device isn't paired with HashBoard, so it can't save the key. Open it on your paired iPad or Samsung.</p>
</section>
<p class="muted"><a href="/">Back to the dashboard</a></p>
<script>
"use strict";
const $ = id => document.getElementById(id);
let phoneKey = null;
try { phoneKey = localStorage.getItem("hashboard-key"); } catch (e) {}
if (!phoneKey) { $("form").classList.add("hidden"); $("unpaired").classList.remove("hidden"); }
function say(text, bad) { $("result").textContent = text; $("result").className = bad ? "bad" : ""; }
$("save").addEventListener("click", async () => {
  const key = $("key").value.trim();
  if (!key) { say("Paste the key first.", true); return; }
  $("save").disabled = true; say("Saving, then checking it with Anthropic (no tokens are used)...");
  try {
    const res = await fetch("/api/agent-key", { method: "POST", cache: "no-store",
      headers: { "Content-Type": "application/json", "Authorization": "Bearer " + phoneKey },
      body: JSON.stringify({ key: key, expires: $("expires").value || "" }) });
    let data = {}; try { data = await res.json(); } catch (e) {}
    $("key").value = "";
    if (!res.ok) { say(data.error || ("It wasn't saved (error " + res.status + ")."), true); return; }
    say("Saved: a key ending in ..." + data.hint + ". " + data.check);
  } catch (e) { say("Couldn't reach the PC (is it awake?). Nothing was saved.", true); }
  finally { $("save").disabled = false; }
});
</script>
</body>
</html>
""";
}
