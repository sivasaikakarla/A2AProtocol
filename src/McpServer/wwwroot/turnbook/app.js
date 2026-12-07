import { example, changeExample } from "./example.js";

import { deviceAvailability, draftOnDevice } from "./device-draft.js";
import { handoffGuide, overviewHTML } from "./overview.js";

const $ = id => document.getElementById(id);
const esc = value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;", "'":"&#39;" })[c]);
const btn = (act, label, style = "", value = "") => `<button type="button" class="btn ${style}" data-act="${act}" data-value="${esc(value)}">${esc(label)}</button>`;
const opt = (v, label, selected) => `<option value="${esc(v)}" ${v === selected ? "selected" : ""}>${esc(label)}</option>`;
const when = date => new Date(date).toLocaleString(undefined, { month:"short", day:"numeric", hour:"numeric", minute:"2-digit" });
const titleCase = v => v.charAt(0).toUpperCase() + v.slice(1);
const sample = example();
const openDraftAtStart = location.hash === "#ai";
let board = sample, user = "", boards = [], teams = [], invitations = [], page = "board", filter = "all", drafting = false;
let busy = false, modalRevision = 0, afterAuth = "", generation = 0;
let requestedBoard = new URLSearchParams(location.hash.slice(1)).get("board");
function retiredLink() {
    sessionStorage.removeItem("turnbook-invite");
    history.replaceState(null,"",location.pathname);
    notify("Invitations now appear in Overview. Ask your teammate to invite your Turnbook username.");
}
const demo = () => board.id === "example";
const actor = () => demo() ? board.state.lead : user;
const path = () => "/boards/" + board.id;
const dialog = $("dialog");

async function api(url, method = "GET", body) {
    const response = await fetch("/api/turnbook" + url, {
        method, headers: { "X-Turnbook-Request":"1", "Content-Type":"application/json" },
        body: body === undefined ? undefined : JSON.stringify(body)
    });
    if (!response.ok) {
        const p = await response.json().catch(() => ({}));
        const error = new Error(p.detail || (response.status === 429 ? "Too many requests. Try again in a minute." : `Request failed (${response.status}).`));
        error.status = response.status;
        throw error;
    }
    return response.status === 204 ? null : response.json();
}

function notify(message = "", error = false) {
    $("feedback").hidden = !message;
    $("feedback").classList.toggle("error", error);
    $("feedback").textContent = message;
}
function show(title, body) {
    $("dialog-title").textContent = title;
    $("dialog-body").innerHTML = body;
    $("dialog-error").hidden = true;
    modalRevision = board.revision;
    if (!dialog.open) dialog.showModal();
}
function fail(error) {
    if (!dialog.open) return notify(error.message, true);
    $("dialog-error").hidden = false;
    $("dialog-error").textContent = error.message;
}
function form(kind, fields, label, extras = "") {
    return `<form data-form="${kind}">${fields}<div class="actions"><button class="btn primary">${esc(label)}</button>${extras}</div></form>`;
}
function itemsHTML(items) {
    if (!items.length) return '<p class="empty">No items here.</p>';
    return items.map(i => `<button class="item" data-act="item" data-value="${esc(i.id)}">
        <span class="dot ${i.status === "done" ? "done" : i.priority}" aria-hidden="true"></span>
        <span><strong>${esc(i.title)}</strong><small>${esc(i.next || "No next action recorded.")}</small>
        <span class="meta">${i.priority === "high" ? "High priority · " : ""}${esc(i.owner ? "@"+i.owner : "Unassigned")}</span></span>
        <span class="chip ${i.status}">${titleCase(i.status)}</span></button>`).join("");
}
function historyHTML() {
    return board.history.length ? board.history.map(h => `<button class="history" data-act="receipt" data-value="${esc(h.id)}"><strong>${esc(h.from)} → ${esc(h.by)}</strong><small>${titleCase(h.outcome)} · ${esc(when(h.closed))}</small></button>`).join("")
        : '<p class="empty">Completed and recalled handoffs will appear here.</p>';
}

function render() {
    const s = board.state, pending = s.pending;
    const overview = page === "overview";
    $("team").textContent = overview ? "@"+user : s.name;
    $("mode").textContent = overview ? "Workspace" : demo() ? "Example board" : "Team board";
    const selected = overview ? "overview" : board.id;
    $("board-picker").innerHTML = [user ? opt("overview","Your overview",selected) : "", opt("example","Example board",selected),
        ...teams.map(t => `<optgroup label="${esc(t.name)}">${boards.filter(b=>b.teamId===t.id).map(b=>opt(b.id,b.name,selected)).join("")}</optgroup>`)].join("");
    $("account-action").textContent = user ? "@"+user+" · Sign out" : "Sign in";
    document.querySelectorAll(".rail nav button").forEach(b => {
        b.classList.toggle("active", b.dataset.act === page);
        b.hidden = (b.dataset.act === "overview" && !user) || (overview && ["log","board"].includes(b.dataset.act));
    });
    if (overview) {
        $("content").innerHTML = overviewHTML(teams,boards,invitations,esc,btn);
        $("content").setAttribute("aria-busy","false");
        return;
    }
    const head = `<div class="heading"><div><h1>${page === "log" ? "Handoff log" : "Shift board"}</h1><p class="sub">${page === "log" ? "See what was sent, who picked it up and which items carried over." : "Track open work and pass it to the next shift."}</p></div>
        ${demo() ? btn("create","Create team board","primary") : btn("invite","Invite teammate")}</div>`;
    if (page === "log") {
        $("content").innerHTML = head + `<section class="panel"><div class="section-head"><h2>Recent handoffs</h2><small>Latest 30</small></div>${historyHTML()}</section>`;
    } else {
        const canAccept = pending && (demo() || (user !== pending.from && (!pending.to || pending.to === user)));
        const canRecall = pending && (actor() === pending.from || user === board.owner);
        const open = s.items.filter(i => i.status !== "done");
        const blocked = s.items.filter(i => i.status === "blocked");
        const done = s.items.filter(i => i.status === "done");
        const rows = filter === "blocked" ? blocked : filter === "done" ? done : filter === "open" ? open : s.items;
        const latest = board.history[0];
        const lead = pending ? `Awaiting pickup${pending.to ? " from @"+esc(pending.to) : ""}` : `@${esc(s.lead)} is on shift`;
        const detail = pending ? `Sent by @${esc(pending.from)} · ${esc(when(pending.sent))}` : `${open.length} open ${open.length === 1 ? "item" : "items"} to carry forward`;
        $("content").innerHTML = head + `<section class="flow ${pending ? "pending" : ""}"><div><h2>${lead}</h2><p>${detail}</p></div><div class="actions">
        ${pending ? btn("pending","View handoff","light") : actor() === s.lead ? btn("publish","Send handoff →","light") : ""}
        ${canAccept ? btn("accept",demo() ? "Try incoming shift" : "Pick up shift","primary") : ""}${canRecall ? btn("recall","Recall","link") : ""}</div></section>
        <div class="grid"><section class="panel"><div class="section-head"><h2>Work queue</h2>${pending ? "" : btn("item","＋ Add item","primary")}</div>
        <div class="tabs">${[["all","All",s.items.length],["open","Open",open.length],["blocked","Blocked",blocked.length],["done","Done",done.length]].map(([v,l,n]) => btn("filter",l+" "+n,filter===v?"active":"",v)).join("")}</div>
        ${itemsHTML(rows)}</section><aside class="side"><section class="panel pad"><h2>Board members</h2>${board.members.map(m => `<div class="line"><span class="avatar" aria-hidden="true">${esc(m[0].toUpperCase())}</span><div><strong>@${esc(m)}</strong>${s.lead === m ? '<div class="tag">Current lead</div>' : ""}</div></div>`).join("")}${!demo() && board.owner === user ? btn("settings","Board settings") : ""}</section>
        <section class="panel pad"><h2>AI drafting</h2><p class="help">${pending ? "Drafting resumes when this handoff is picked up or recalled." : "Turn shift notes into work items and check the evidence for each suggestion."}</p>${btn("draft","Draft from notes")}</section>
        ${latest ? `<section class="panel pad"><h2>Last handoff</h2><p class="help">@${esc(latest.from)} → @${esc(latest.by)}<br>${esc(when(latest.closed))}</p>${btn("receipt","View receipt","",latest.id)}</section>` : ""}</aside></div>
        ${demo() ? '<p class="preview-note">Try editing an item or sending a handoff. Example changes stay in this tab.</p>' : ""}`;
    }
    document.querySelectorAll(".tabs button").forEach(b => b.setAttribute("aria-pressed", String(b.dataset.value === filter)));
    $("content").setAttribute("aria-busy","false");
}

async function refresh(id = board.id) {
    const epoch = ++generation;
    const next = id === "example" ? sample : await api("/boards/"+id);
    if (epoch !== generation) return;
    board = next;
    render();
}
async function home() {
    const data = await api("/me");
    user = data.user; boards = data.boards; teams = data.teams; invitations = data.invitations;
}
function openOverview() {
    generation++; page = "overview"; requestedBoard = null; history.replaceState(null,"","/"); render();
}
async function pickBoard(id) {
    page = "board"; filter = "all";
    await refresh(id);
    requestedBoard = id;
    history.replaceState(null,"",id === "example" ? "/" : "/#board="+id);
}
async function mutate(action, body = {}, method = "POST") {
    if (demo()) changeExample(board,action,body,actor());
    else await api(path()+"/"+action,method,{ ...body, revision:modalRevision });
    dialog.close();
    await refresh();
}

function auth(mode = "login") {
    const signup = mode === "signup", recover = mode === "recover";
    show(signup ? "Create your account" : recover ? "Recover your account" : "Sign in", form(mode,
        `<label for="handle">Username</label><input id="handle" name="handle" autocomplete="username" minlength="3" maxlength="32" required>
        ${recover ? '<label for="recovery">Recovery code</label><input id="recovery" name="recovery" autocomplete="off" required>' : ""}
        <label for="password">${recover ? "New password" : "Password"}</label><input type="password" id="password" name="password" autocomplete="${mode === "login" ? "current-password" : "new-password"}" minlength="12" maxlength="128" required>
        ${mode !== "login" ? '<small>Use at least 12 characters.</small>' : ""}`,
        signup ? "Create account" : recover ? "Reset password" : "Sign in",
        btn(signup || recover ? "login" : "signup",signup || recover ? "Sign in instead" : "Create account","link") + (mode === "login" ? btn("recover","Forgot password?","link") : "") + (mode === "login" ? '<a href="/admin/index.html">Deployment admin</a>' : "")));
}
function newBoard() {
    const owned = teams.filter(t=>t.canManage);
    show("Create a team board",form("create",
        `<label for="team-choice">Team</label><select name="teamId" id="team-choice">${owned.map(t=>opt(t.id,t.name,owned[0]?.id)).join("")}${opt("","Create a new team",owned[0]?.id || "")}</select>
        <div id="team-field"><label for="team-name">New team name</label><input id="team-name" name="teamName" placeholder="Support" list="team-examples" maxlength="64"><datalist id="team-examples"><option>Support</option><option>Tech</option><option>IT</option><option>HR</option></datalist></div>
        <label for="board-name">Board name</label><input id="board-name" name="name" placeholder="Customer tickets" maxlength="64" required><p class="help">A team groups people. A board holds a queue of work shared across shifts.</p>`,"Create board"));
    const sync = () => { const creating = !$("team-choice").value; $("team-field").hidden = !creating; $("team-name").required = creating; };
    $("team-choice").addEventListener("change",sync); sync();
}
async function afterLogin() {
    await home();
    const wanted = boards.find(b=>b.id === requestedBoard);
    openOverview();
    if (afterAuth === "create") { afterAuth = ""; newBoard(); }
    else { dialog.close(); if (wanted) await pickBoard(wanted.id); }
}
function itemForm(id) {
    const i = board.state.items.find(x => x.id === id) || {title:"", next:"", owner:"", priority:"normal", status:"open"};
    if (board.state.pending) return show(i.title,`<p class="note">${esc(i.next)}</p><small>${esc(i.owner || "Unassigned")} · ${i.status}</small>`);
    show(id ? "Edit work item" : "Add work item",form("item",`<input type="hidden" name="id" value="${esc(id)}">
    <label for="item-title">What needs attention?</label><input id="item-title" name="title" value="${esc(i.title)}" maxlength="140" required>
    <label for="item-next">Next action</label><textarea id="item-next" name="next" rows="3" maxlength="900">${esc(i.next)}</textarea>
    <label for="item-owner">Owner</label><select id="item-owner" name="owner">${opt("","Unassigned",i.owner)}${board.members.map(m=>opt(m,"@"+m,i.owner)).join("")}</select>
    <div class="pair"><div><label for="priority">Priority</label><select id="priority" name="priority">${["normal","high"].map(p=>opt(p,titleCase(p),i.priority)).join("")}</select></div>
    <div><label for="status">Status</label><select id="status" name="status">${["open","blocked","done"].map(v=>opt(v,titleCase(v),i.status)).join("")}</select></div></div>`,"Save item"));
}

function packetHTML(p) {
    return `<p class="help">From @${esc(p.from)} · ${esc(when(p.sent))}</p><p class="note">${esc(p.note)}</p><h3>Shift snapshot · ${p.items.length} items</h3>
        ${p.items.map(i=>`<div class="receipt-item"><strong>${esc(i.title)}</strong><p>${esc(i.next)}</p><small>${esc(i.owner || "Unassigned")} · ${i.priority} priority · ${i.status}</small></div>`).join("")}`;
}
let proposals = [];
function reviewDraft(list) {
    proposals = list;
    if (!list.length) return show("Review draft",'<p>No supported open items were found in those notes.</p>');
    show("Review draft",form("proposals",`<p class="help">Choose the items to add. Edit titles and next actions before saving.</p>${list.map((p,i)=>`<div class="proposal">
        <label><input type="checkbox" name="keep${i}" checked>Include item ${i+1}</label>
        <label for="pt${i}">Title</label><input id="pt${i}" name="title${i}" value="${esc(p.title)}" maxlength="140">
        <label for="pn${i}">Next action</label><textarea id="pn${i}" name="next${i}" maxlength="900">${esc(p.next)}</textarea>
        <blockquote class="quote">${esc(p.quote)}</blockquote></div>`).join("")}`,"Add selected items"));
}

async function click(action, value) {
    if (action === "close") return dialog.close();
    if (action === "board" || action === "log") { page = action; render(); return; }
    if (action === "overview") { await home(); openOverview(); return; }
    if (action === "guide") return show("How a handoff works",handoffGuide());
    if (action === "open-board" || action === "pickup-board") {
        await pickBoard(value);
        if (action === "pickup-board") {
            const p = board.state.pending;
            if (p && p.from !== user && (!p.to || p.to === user)) return click("accept");
            notify("This handoff is no longer available for pickup.");
        }
        return;
    }
    if (action === "filter") { filter = value; render(); return; }
    if (action === "item") return itemForm(value);
    if (action === "auth") {
        afterAuth = "";
        if (!user) return auth();
        return show("Sign out",form("logout",`<p>End the session for @${esc(user)} on this browser.</p>`,"Sign out"));
    }
    if (["signup","login","recover"].includes(action)) return auth(action);
    if (action === "continue") return afterLogin();
    if (action === "create") { afterAuth = "create"; return user ? newBoard() : auth("signup"); }
    if (action === "roster") {
        const team = teams.find(t=>t.id===value);
        const people = await api("/teams/"+value+"/members");
        const add = team.canManage ? form("team-invite",`<input type="hidden" name="team" value="${esc(value)}">
            <label for="invite-username">Teammate’s Turnbook username</label><input id="invite-username" name="handle" maxlength="33" required autocomplete="off">
            <p class="help">They must have an account. They can accept under Overview → Invitations.</p>`,"Invite to team") : "";
        return show(team.name+" roster",`<ul>${people.map(h=>`<li>@${esc(h)}</li>`).join("")}</ul>`+add);
    }
    if (action === "invite") {
        const {teamId,people} = await api(path()+"/invitees");
        const eligible = people.filter(p=>!p.onBoard && !p.pending);
        const pending = people.filter(p=>p.pending);
        const team = teams.find(t=>t.id===teamId);
        const picker = eligible.length ? form("board-invite",`<label for="invite-person">Teammate</label><select id="invite-person" name="handle">${eligible.map(p=>opt(p.handle,"@"+p.handle,"")).join("")}</select>`,"Invite to board") :
            '<p class="help">No teammates are available to invite. New teammates appear here after they join the team.</p>';
        const waiting = pending.length ? `<p class="help">Awaiting acceptance: ${pending.map(p=>"@"+esc(p.handle)).join(", ")}</p>` : "";
        return show("Invite to "+board.state.name,`<p>Choose a teammate from ${esc(team.name)}.</p>`+picker+waiting+btn("roster","Team roster","link",teamId));
    }
    if (action === "accept-invite" || action === "decline-invite") {
        const accept = action === "accept-invite";
        const result = await api("/invitations/"+value+(accept?"/accept":"/decline"),"POST");
        await home();
        if (accept && result.boardId) { await pickBoard(result.boardId); notify("You joined this board."); }
        else { openOverview(); notify(accept ? "You joined the team. Board invitations will appear here." : "Invitation declined."); }
        return;
    }
    if (action === "copy") { await navigator.clipboard.writeText($("copy-value").value); $("copy-note").textContent="Copied."; return; }
    if (action === "settings") {
        const others = board.members.filter(m=>m!==user);
        const removal = board.state.pending ? '<p class="help">Recall or complete the handoff before removing members.</p>' :
            others.length ? form("remove-member", '<label for="remove-user">Remove teammate</label><select id="remove-user" name="value">'+others.map(m=>opt(m,"@"+m,"")).join("")+'</select><p class="help">Removing a teammate revokes board access and unassigns their current work. If they lead the shift, you take over.</p>',"Remove teammate") : "";
        return show("Board settings", removal + form("delete", '<label for="delete-name">Delete this board and its receipts</label><p class="help">Type the board name to permanently delete it.</p><input id="delete-name" name="value" required autocomplete="off" placeholder="'+esc(board.state.name)+'">', "Delete board"));
    }
    if (action === "publish") {
        show("Send shift handoff",form("publish",`<p class="help">Send a snapshot of this queue. The incoming lead will pick it up and carry the unfinished items forward.</p>
        <label for="to">Incoming lead</label><select id="to" name="to">${opt("","Next available teammate","")}${board.members.filter(m=>m!==actor()).map(m=>opt(m,"@"+m,"")).join("")}</select>
        <label for="note">What should the next shift know?</label><textarea id="note" name="note" rows="4" maxlength="1800" required></textarea>`,"Send handoff")); return;
    }
    if (action === "accept" || action === "recall") {
        const accept = action === "accept";
        show(accept ? "Pick up shift" : "Recall handoff",form(action,packetHTML(board.state.pending),accept ? "Acknowledge & take lead" : "Recall and reopen queue")); return;
    }
    if (action === "pending") return show("Pending handoff",packetHTML(board.state.pending));
    if (action === "receipt") {
        const r = demo() ? board.receipts[value] : await api(path()+"/history/"+value);
        return show("Handoff receipt",`<p class="notice">${titleCase(r.outcome)} by @${esc(r.by)} · ${esc(when(r.closed))}</p>`+packetHTML(r.packet));
    }
    if (action === "draft-board") { await pickBoard(value); return openDraft(); }
    if (action === "draft") return openDraft();
    if (action === "sample-draft") {
        const note = "The refund has been sent. Check the tracking update at 15:00.";
        return show("Sample AI draft",`<h3>Example shift note</h3><p>${esc(note)}</p><h3>Suggested open item</h3>
            <p>Follow up on tracking</p><blockquote class="quote">Check the tracking update at 15:00.</blockquote>
            <p class="help">The refund was completed. Only the tracking follow-up is suggested. This example is prerecorded.</p>`);
    }
}

async function openDraft() {
    const sampleButton = btn("sample-draft","Review sample draft","link");
    if (page === "overview") {
        const choices = boards.map(b=>btn("draft-board",b.name+" · "+teams.find(t=>t.id===b.teamId)?.name,"",b.id)).join("");
        return show("AI drafting",`<p>${choices ? "Choose the board where you want to draft work items." : "Create or join a board to draft your own work items."}</p><div class="actions">${choices}${sampleButton}</div>`);
    }
    if (board.state.pending) return show("AI drafting",'<p>Pick up or recall the pending handoff to reopen the queue for drafting.</p>'+sampleButton);
    const hosted = !demo() && drafting;
    const available = hosted ? "available" : await deviceAvailability();
    if (!["available","downloadable","downloading"].includes(available)) {
        return show("AI drafting",'<p>On-device AI is unavailable in this browser. Try a supported desktop Chrome device to draft your own notes.</p>'+
            (demo() && drafting ? '<p>Sign in and open a team board to use hosted drafting.</p>' : '<p class="help">Hosted NVIDIA drafting is off on this deployment.</p>')+
            '<p><a href="https://developer.chrome.com/docs/ai/get-started#required_hardware">Check Chrome device requirements</a></p>'+sampleButton);
    }
    const download = available !== "available";
    const info = hosted ? "Hosted AI is active. NVIDIA processes the shift notes you submit." :
        (download ? "Chrome needs a model download first. It may be several gigabytes. Start it when you are ready." : "On-device AI is ready.") +
        " Your browser processes the notes in English on this device.";
    return show("Draft items from shift notes",form(hosted ? "draft" : "device-draft",
        `<p class="help">${info} Two agents propose open items and check the supporting text. You choose what to save.</p>
        <label for="notes">Shift notes</label><textarea id="notes" name="notes" rows="6" maxlength="6000" required></textarea>`,
        download ? "Download model & draft" : "Generate draft",sampleButton));
}

let deviceJob;
async function submit(kind, data) {
    if (["signup","login","recover"].includes(kind)) {
        const result = await api("/"+kind,"POST",data);
        await home(); render();
        if (!result.recovery) return afterLogin();
        show("Save your recovery code",`<p class="help">Keep this code in a password manager. It lets you reset your password if you lose access.</p>
        <label for="copy-value">Recovery code</label><input id="copy-value" class="secret" readonly value="${esc(result.recovery)}"><div class="actions dialog-actions">${btn("copy","Copy code")}${btn("continue","I saved it · Continue","primary")}<small id="copy-note"></small></div>`); return;
    }
    if (kind === "create") {
        const result = await api("/boards","POST",{value:data.name,teamId:data.teamId || null,teamName:data.teamId ? null : data.teamName});
        afterAuth=""; await home(); dialog.close(); await pickBoard(result.id); return;
    }
    if (kind === "remove-member" || kind === "delete") {
        if (kind === "delete" && data.value !== board.state.name) throw Error("Enter the exact board name.");
        await api(path()+"/"+kind,"POST",{revision:modalRevision,value:data.value});
        dialog.close(); await home();
        if (kind === "delete") openOverview(); else await pickBoard(board.id);
        return;
    }
    if (kind === "logout") { await api("/logout","POST"); location.assign("/"); return; }
    if (kind === "team-invite" || kind === "board-invite") {
        const scope = kind === "team-invite" ? "/teams/"+data.team : path();
        await api(scope+"/invitations","POST",{value:data.handle});
        dialog.close(); notify("Invitation sent. Ask your teammate to open Overview → Invitations."); return;
    }
    if (kind === "item") {
        const {id,...item}=data;
        return mutate(id ? "items/"+id : "items", id ? {item} : {items:[item]},id?"PUT":"POST");
    }
    if (kind === "publish") return mutate("publish",data);
    if (kind === "accept" || kind === "recall") return mutate(kind);
    if (kind === "draft" || kind === "device-draft") {
        const status = document.createElement("p");
        status.className = "help"; status.setAttribute("role","status");
        status.textContent = "The intake agent and evidence reviewer are checking your notes…";
        $("dialog-body").append(status);
        if (kind === "draft") {
            try { return reviewDraft(await api(path()+"/draft","POST",{value:data.notes})); }
            finally { status.remove(); }
        }
        const cancel = document.createElement("button");
        const controller = new AbortController();
        deviceJob = controller; cancel.type="button"; cancel.className="btn"; cancel.textContent="Cancel drafting";
        cancel.onclick=()=>controller.abort(); status.after(cancel);
        try { reviewDraft(await draftOnDevice(data.notes,controller.signal,text=>status.textContent=text)); }
        catch { throw Error(controller.signal.aborted ? "Drafting cancelled." : "Chrome could not finish this draft. Check the model download or try shorter notes."); }
        finally { deviceJob=null; status.remove(); cancel.remove(); }
        return;
    }
    if (kind === "proposals") {
        const items=proposals.flatMap((_,i)=>data["keep"+i] ? [{title:data["title"+i].trim(),next:data["next"+i].trim(),owner:"",priority:"normal",status:"open"}] : []);
        if (!items.length || items.some(i=>!i.title)) throw Error("Select at least one item and give each selected item a title.");
        return mutate("items",{items});
    }
}

async function run(task) {
    if (busy) return;
    busy=true;
    const buttons=[...document.querySelectorAll("button:not(:disabled)")];
    buttons.forEach(b=>b.disabled=true);
    $("dialog-error").hidden=true;
    try { await task(); }
    catch (e) {
        if (e.status===409 && !demo() && page!=="overview") {
            await refresh().catch(()=>{});
            if (dialog.querySelector('form[data-form="accept"],form[data-form="recall"]')) dialog.close();
        }
        fail(e);
    } finally { busy=false; buttons.forEach(b=>b.disabled=false); }
}
document.addEventListener("click",e=>{
    const b=e.target.closest("button[data-act]");
    if (b) run(()=>click(b.dataset.act,b.dataset.value || ""));
});
document.addEventListener("submit",e=>{
    const f=e.target.closest("form[data-form]"); if (!f) return;
    e.preventDefault();
    const data=Object.fromEntries(new FormData(f));
    run(()=>submit(f.dataset.form,data));
});
dialog.addEventListener("cancel",e=>{ if(busy) { e.preventDefault(); deviceJob?.abort(); } });
$("board-picker").addEventListener("change",e=>run(async()=>{const id=e.target.value; if (id==="overview") { await home(); openOverview(); } else await pickBoard(id);}));
async function boot() {
    if (new URLSearchParams(location.hash.slice(1)).has("invite") || sessionStorage.getItem("turnbook-invite")) retiredLink();
    render();
    try {
        const features=await api("/features"); drafting=features.drafting;
        await home();

        const wanted=new URLSearchParams(location.hash.slice(1)).get("board");
        if (boards.some(b=>b.id===wanted)) await pickBoard(wanted); else openOverview();
    } catch(e) {
        if(e.status!==401) notify(e.message,true);
    }
}
await boot();
if (openDraftAtStart) await run(openDraft);
window.addEventListener("hashchange", () => run(async () => {
    const params = new URLSearchParams(location.hash.slice(1));
    if (location.hash === "#ai") return openDraft();
    if (params.has("invite")) retiredLink();
    else if (user && boards.some(b => b.id === params.get("board"))) {
        await pickBoard(params.get("board"));
    }
}));
setInterval(async()=>{
    if ((page==="overview" || !demo()) && !dialog.open && !busy && !document.hidden) {
        try {
            if (page==="overview") { await home(); if (page==="overview" && !dialog.open) render(); }
            else await refresh();
        }
        catch(e) {
            if (e.status === 401 || e.status === 404) {
                if (e.status === 401) { user = ""; boards = []; teams = []; }
                else await home().catch(()=>{ boards = []; });
                if (user) openOverview(); else await pickBoard("example");
            }
            notify(e.message,true);
        }
    }
},15000);
