using McpServer.Workspaces;

namespace McpServer.Handoffs;

internal sealed record WorkItem(Guid Id, string Title, string Next, string Owner, string Priority, string Status);
internal sealed record ItemInput(string Title, string Next, string Owner, string Priority, string Status);
internal sealed record Packet(Guid Id, string From, string To, string Note, DateTimeOffset Sent, List<WorkItem> Items);
internal sealed record Receipt(Packet Packet, string By, DateTimeOffset Closed, string Outcome);
internal sealed class Board
{
    public required string Name { get; init; }
    public required string Lead { get; set; }
    public List<WorkItem> Items { get; set; } = [];
    public Packet? Pending { get; set; }

    public void SaveItem(Guid? id, ItemInput input, string[] members)
    {
        Editable();
        var title = Field(input.Title, 140, "Item title");
        var next = Field(input.Next, 900, "Next action", optional: true);
        var owner = Member(input.Owner, members);
        if (input.Priority is not ("normal" or "high") || input.Status is not ("open" or "blocked" or "done"))
            throw new WorkspaceError(400, "Choose a valid priority and status.");
        var item = new WorkItem(id ?? Guid.NewGuid(), title, next, owner, input.Priority, input.Status);
        if (id is null)
        {
            if (Items.Count >= 80) throw new WorkspaceError(409, "A shift can contain up to 80 items.");
            Items.Add(item);
            return;
        }
        var index = Items.FindIndex(i => i.Id == id);
        if (index < 0) throw new WorkspaceError(404, "Item not found.");
        Items[index] = item;
    }

    public void Publish(string user, string to, string note, string[] members)
    {
        Editable();
        if (user != Lead) throw new WorkspaceError(403, "Only the current shift lead can send the handoff.");
        if (to == user) throw new WorkspaceError(400, "Choose a different teammate to receive the handoff.");
        Pending = new(Guid.NewGuid(), user, Member(to, members), Field(note, 1800, "Handoff note"),
            DateTimeOffset.UtcNow, [.. Items]);
    }

    public Receipt Close(string user, string owner, bool accept)
    {
        var packet = Pending ?? throw new WorkspaceError(409, "There is no handoff to pick up.");
        if (accept)
        {
            if (user == packet.From || (packet.To != "" && user != packet.To))
                throw new WorkspaceError(403, "This handoff needs its incoming teammate.");
            Lead = user;
            Items = Items.Where(i => i.Status != "done").ToList();
        }
        else if (user != packet.From && user != owner)
            throw new WorkspaceError(403, "Only the sender or board creator can recall the handoff.");
        Pending = null;
        return new(packet, user, DateTimeOffset.UtcNow, accept ? "accepted" : "recalled");
    }

    internal void Editable()
    {
        if (Pending != null) throw new WorkspaceError(409, "Pick up or recall the pending handoff before editing.");
    }

    internal static string Field(string? value, int max, string label, bool optional = false)
    {
        var text = value?.Trim() ?? "";
        if ((!optional && text.Length == 0) || text.Length > max || text.Contains('\0'))
            throw new WorkspaceError(400, $"{label} must be {(optional ? 0 : 1)}–{max} characters.");
        return text;
    }

    private static string Member(string? name, string[] members)
    {
        if (string.IsNullOrEmpty(name)) return "";
        if (!members.Contains(name)) throw new WorkspaceError(400, "Choose a member of this board.");
        return name;
    }
}
