const $ = id => document.getElementById(id);
const view = $("view"), dialog = $("detail"), body = $("detail-body");
let page = 0;
function el(tag, text, cls) {
    const node = document.createElement(tag);
    if (text !== undefined) node.textContent = text;
    if (cls) node.className = cls;
    return node;
}
function button(label, action) {
    const node = el("button", label, "btn");
    node.addEventListener("click", async () => {
        node.disabled = true;
        try { await action(); } catch (e) { if (dialog.open) dialog.close(); $("status").textContent = e.message; }
        finally { node.disabled = false; }
    });
    return node;
}
function signedOut() {
    view.replaceChildren(); $("logout").hidden = true; $("login").hidden = false;
    if (dialog.open) dialog.close();
}
async function api(path, method = "GET", data) {
    const res = await fetch("/api/turnbook/admin" + path, {method,headers:{"Content-Type":"application/json","X-Turnbook-Request":"1"},body:JSON.stringify(data)});
    if (res.status === 401) { signedOut(); throw Error("Enter your administrator credentials to continue."); }
    if (!res.ok) throw Error("Request failed (" + res.status + ").");
    return res.status === 204 ? null : res.json();
}
function detail(title, ...nodes) {
    $("detail-title").textContent = title; body.replaceChildren(...nodes);
    if (!dialog.open) dialog.showModal();
}
function items(list) {
    const rows = el("ul");
    for (const item of list) rows.append(el("li", item.title + " · " + item.status + (item.owner ? " · @" + item.owner : "") + (item.next ? " — " + item.next : "")));
    return rows;
}
async function inspect(id) {
    const board = await api("/boards/" + id), p = board.state.pending;
    const nodes = [el("p","Creator @" + board.owner + " · Lead @" + board.state.lead),el("p","Members: " + board.members.join(", ")),el("h3","Current queue"),items(board.state.items)];
    if (p) nodes.push(el("h3","Awaiting pickup"),el("p","From @" + p.from + " to " + (p.to ? "@"+p.to : "the next available teammate")),el("p",p.note));
    nodes.push(el("h3","Recent handoffs"));
    for (const h of board.history) nodes.push(button(h.outcome + " · @" + h.by + " · " + new Date(h.closed).toLocaleString(), async () => {
        const r = await api("/boards/" + id + "/history/" + h.id);
        detail("Handoff receipt",el("p",r.outcome + " by @" + r.by + " · sent by @" + r.packet.from),el("p",r.packet.note),items(r.packet.items),button("Back to board",()=>inspect(id)));
    }));
    detail(board.state.name,...nodes);
}
async function overview() {
    const data = await api("/overview?page=" + page);
    $("status").textContent = ""; $("login").hidden = true; $("logout").hidden = false;
    const stats = el("div",undefined,"metrics");
    for (const [label,value] of [["Accounts",data.users],["Teams",data.teams],["Boards",data.boardCount],["Awaiting pickup",data.pending]]) {
        const cell = el("div"); cell.append(el("strong",value),el("span",label)); stats.append(cell);
    }
    const boards = el("section",undefined,"panel pad"), users = el("section",undefined,"panel pad");
    boards.append(el("h2","Boards by team"));
    for (const b of data.directory) { const row = el("div",undefined,"directory-row"); row.append(el("span",b.team + " / " + b.name),button("Inspect board",()=>inspect(b.id))); boards.append(row); }
    users.append(el("h2","Accounts"));
    for (const handle of data.handles) { const row = el("div",undefined,"directory-row"); row.append(el("span","@"+handle),button("Manage sessions",() =>
        detail("Sign out @" + handle + "?",el("p","This ends all current Turnbook sessions for this teammate."),button("Sign out all sessions",async () => {
            const {revoked} = await api("/users/" + encodeURIComponent(handle) + "/sign-out","POST"); dialog.close(); $("status").textContent = "Sessions ended: " + revoked;
        })))); users.append(row); }
    const nav = el("div",undefined,"actions"); nav.append(el("span","Page " + (page+1)));
    if (page) nav.append(button("Previous",async()=>{page--; await overview();}));
    if (data.hasNext) nav.append(button("Next",async()=>{page++; await overview();}));
    view.replaceChildren(stats,boards,users,nav);
}
$("close").onclick = () => dialog.close();
$("logout").onclick = async () => { try { await api("/logout","POST"); page=0; signedOut(); } catch(e) { $("status").textContent=e.message; } };
$("login").onsubmit = async e => { e.preventDefault(); try {
    await api("/login","POST",Object.fromEntries(new FormData(e.target))); e.target.reset(); page=0; await overview();
} catch (e) { $("status").textContent=e.message; } };
try { await overview(); } catch(e) { signedOut(); $("status").textContent=e.message; }
