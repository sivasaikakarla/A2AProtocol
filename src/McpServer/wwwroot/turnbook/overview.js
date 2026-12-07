export function handoffGuide() {
    return `<ol class="guide"><li><strong>Create a board.</strong> The first shift lead names the team and board, then adds work items and their next actions.</li>
    <li><strong>Invite the incoming teammate.</strong> On the shift board, the creator chooses <b>Invite teammate</b> and shares the single-use link. The teammate signs in with their own account and chooses <b>Join board</b>.</li>
    <li><strong>Send the shift.</strong> The current lead chooses <b>Send handoff</b>, selects the teammate or <b>Next available teammate</b>, adds a note, and sends the snapshot.</li>
    <li><strong>Pick it up.</strong> The incoming teammate opens <b>Overview → Ready for pickup → Review &amp; pick up</b>, reads the snapshot, then chooses <b>Acknowledge &amp; take lead</b>. An open board also has a <b>Pick up shift</b> button.</li>
    <li><strong>Check the receipt.</strong> Both teammates can open <b>Handoff log</b>. Open and blocked work stays on the board. The receipt keeps the full snapshot, including completed work.</li></ol>
    <p class="help">Testing by yourself? Open the invite in a private window and create a second account there. To rehearse without accounts, send a handoff on the example board and choose <b>Try incoming shift</b>.</p>`;
}

export function overviewHTML(teams, boards, esc, btn) {
    const ready = boards.filter(b => b.canPickUp);
    const teamName = new Map(teams.map(t => [t.id,t.name]));
    const counts = [["Teams",teams.length],["Boards",boards.length],["Ready for pickup",ready.length]]
        .map(([label,n])=>`<div><strong>${n}</strong><span>${label}</span></div>`).join("");
    const inbox = ready.map(b=>`<div class="directory-row"><div><strong>${esc(b.name)}</strong><small>${esc(teamName.get(b.teamId))} · From @${esc(b.from)} · ${b.to ? "Assigned to you" : "Next available teammate"}</small></div>${btn("pickup-board","Review & pick up","primary",b.id)}</div>`).join("");
    const byTeam = teams.map(t=>`<section class="panel pad"><h2>${esc(t.name)}</h2>${boards.filter(b=>b.teamId===t.id).map(b=>
        `<div class="directory-row"><div><strong>${esc(b.name)}</strong><small>${b.from ? "Awaiting pickup" + (b.to ? " by @"+esc(b.to) : " by a teammate") : "On shift · @"+esc(b.lead)}</small></div>${btn("open-board","Open board","",b.id)}</div>`).join("")}</section>`).join("");
    return `<div class="heading"><div><h1>Your overview</h1><p class="sub">Your teams, their boards, and the shifts waiting for you.</p></div>${btn("create","Create board","primary")}</div>
    <div class="metrics">${counts}</div>
    <section class="panel pad"><h2>Ready for pickup</h2>${inbox || '<p class="help">You’re caught up. Handoffs sent to you or the next available teammate appear here.</p>'}</section>
    <h2 class="group-heading">Your teams and boards</h2>${byTeam || '<p class="empty">Create your first team and board, or open an invitation from your board creator.</p>'}
    <details class="panel pad guide-box"><summary>How a handoff works</summary>${handoffGuide()}</details>`;
}
