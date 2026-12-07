// The public example runs in this tab only. Team boards use the authenticated API.
export function example() {
    const closed = new Date(Date.now() - 75 * 60000).toISOString();
    const items = [
        { id: "queues", title: "Clear the weekend refund queue", next: "Review the nine requests waiting for a second approval.", priority: "high", status: "open", owner: "alex" },
        { id: "tracking", title: "Follow up on missing tracking links", next: "The carrier is investigating. Check their reply before updating the three customers.", priority: "normal", status: "blocked", owner: "jules" },
        { id: "help", title: "Publish the updated returns guide", next: "The new guide is live in the help centre.", priority: "normal", status: "done", owner: "mina" }
    ];
    const previous = { packet: { id: "earlier", from: "mina", to: "alex", note: "The carrier thread is still open. Refund approvals are the first priority.", sent: closed, items: structuredClone(items.slice(0, 2)) }, by: "alex", closed, outcome: "accepted" };
    return { id: "example", owner: "alex", revision: 1, members: ["alex","jules","mina"], state: { name: "Customer support", lead: "alex", pending: null, items }, history: [summary(previous)], receipts: { earlier: previous } };
}
function summary(r) { return { id: r.packet.id, from: r.packet.from, by: r.by, outcome: r.outcome, closed: r.closed }; }

export function changeExample(board, action, body, user) {
    const s = board.state;
    if (action === "items") s.items.push(...body.items.map(i => ({ ...i, id: crypto.randomUUID() })));
    else if (action.startsWith("items/")) Object.assign(s.items.find(i => i.id === action.slice(6)), body.item);
    else if (action === "publish") s.pending = { id: crypto.randomUUID(), from: user, to: body.to, note: body.note, sent: new Date().toISOString(), items: structuredClone(s.items) };
    else {
        const by = action === "accept" ? s.pending.to || board.members.find(m => m !== user) : user;
        const receipt = { packet: s.pending, by, closed: new Date().toISOString(), outcome: action === "accept" ? "accepted" : "recalled" };
        board.receipts[receipt.packet.id] = receipt;
        board.history.unshift(summary(receipt));
        if (action === "accept") { s.lead = by; s.items = s.items.filter(i => i.status !== "done"); }
        s.pending = null;
    }
    board.revision++;
}
