"use strict";

const byId = id => document.getElementById(id);
let session;
const base = () => "/v1/workspaces/" + session.id;

function notice(message, error = false) {
    const box = byId("notice");
    box.hidden = !message;
    box.classList.toggle("error", error);
    box.textContent = message;
}

async function request(url, key, method = "GET", body, contentType) {
    const headers = { Authorization: "Bearer " + key };
    if (contentType) headers["Content-Type"] = contentType;
    const response = await fetch(url, { method, headers, body });
    if (!response.ok) {
        const problem = await response.json().catch(() => ({}));
        throw new Error(problem.detail || "Request failed (HTTP " + response.status + ").");
    }
    return response.status === 204 ? null : response.json();
}

function action(element, event, task) {
    element.addEventListener(event, async e => {
        e.preventDefault();
        // Keep session state stable while a request is in flight.
        const controls = [...document.querySelectorAll("button:not(:disabled)")];
        controls.forEach(b => b.disabled = true);
        notice("");
        try { await task(e); }
        catch (error) { notice(error.message, true); }
        finally { controls.forEach(b => b.disabled = false); }
    });
}

function element(tag, value) {
    const node = document.createElement(tag);
    node.textContent = value;
    return node;
}

function showKey(label, key) {
    const input = document.createElement("input");
    input.type = "password";
    input.readOnly = true;
    input.value = key;
    input.id = label.toLowerCase().replaceAll(" ", "-");
    const title = element("label", label);
    title.htmlFor = input.id;
    const row = document.createElement("div");
    row.className = "key-row";
    const toggle = element("button", "Show");
    toggle.onclick = () => {
        input.type = input.type === "password" ? "text" : "password";
        toggle.textContent = input.type === "password" ? "Show" : "Hide";
    };
    row.append(input, toggle);
    byId("key-fields").append(title, row);
    byId("new-keys").hidden = false;
}

async function refreshDocuments() {
    const docs = await request(base() + "/documents", session.key);
    const list = byId("documents");
    list.replaceChildren();
    if (!docs.length) list.append(element("li", "No documents indexed yet."));
    for (const doc of docs) {
        const item = element("li", doc.name + " · " + doc.passages + (doc.passages === 1 ? " passage" : " passages"));
        if (session.canManage) {
            const remove = element("button", "Remove");
            remove.setAttribute("aria-label", "Remove " + doc.name);
            action(remove, "click", async () => {
                if (!confirm("Remove “" + doc.name + "” and its indexed passages?")) return;
                await request(base() + "/documents/" + doc.id, session.key, "DELETE");
                byId("results").replaceChildren();
                await refreshDocuments();
            });
            item.append(remove);
        }
        list.append(item);
    }
}

async function openWorkspace(id, key) {
    const uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;
    if (!uuid.test(id)) throw new Error("Enter a valid workspace UUID.");
    const info = await request("/v1/workspaces/" + id + "/connection", key);
    session = { id, key, canManage: info.canManage };
    byId("active-id").textContent = id;
    byId("client-json").textContent = JSON.stringify(info.mcp, null, 2);
    byId("reader-access").hidden = byId("upload-form").hidden = !info.canManage;
    byId("provider-note").hidden = byId("research").hidden = !info.researchEnabled;
    byId("desk").hidden = byId("disconnect").hidden = false;
    byId("welcome").hidden = true;
    byId("open-form").reset();
    byId("new-form").reset();
    await refreshDocuments();
}

function tab(create) {
    byId("new-form").hidden = !create;
    byId("open-form").hidden = create;
    byId("new-tab").setAttribute("aria-pressed", String(create));
    byId("open-tab").setAttribute("aria-pressed", String(!create));
    notice("");
}
byId("open-tab").onclick = () => tab(false);
byId("new-tab").onclick = () => tab(true);
byId("disconnect").onclick = () => location.reload();
action(byId("open-form"), "submit", () => openWorkspace(byId("space-id").value.trim(), byId("access-key").value.trim()));
action(byId("new-form"), "submit", async () => {
    const data = await request("/v1/workspaces", byId("provision-key").value.trim(), "POST");
    // The provisioning response is the only copy of these keys.
    byId("welcome").hidden = true;
    byId("desk").hidden = false;
    byId("active-id").textContent = data.id;
    showKey("Owner key", data.ownerKey);
    showKey("Reader key", data.readerKey);
    await openWorkspace(data.id, data.ownerKey);
});
action(byId("upload-form"), "submit", async () => {
    const file = byId("file").files[0];
    if (!file || file.size > 4 * 1024 * 1024) throw new Error("Choose a file of up to 4 MiB.");
    notice("Indexing " + file.name + "…");
    const doc = await request(base() + "/documents?filename=" + encodeURIComponent(file.name), session.key, "POST", file, "application/octet-stream");
    byId("upload-form").reset();
    await refreshDocuments();
    notice(doc.name + " is indexed.");
});
action(byId("query-form"), "submit", async e => {
    const mode = e.submitter?.value || "search";
    const output = byId("results");
    output.replaceChildren();
    notice(mode === "search" ? "Searching documents…" : "Researcher and evidence reviewer are working…");
    const data = await request(base() + "/" + mode, session.key, "POST", JSON.stringify({ query: byId("query").value }), "application/json");
    notice("");
    const hits = mode === "search" ? data : data.findings;
    if (!hits.length) output.append(element("p", mode === "search" ? "No matching passages." : "The reviewer found insufficient evidence."));
    for (const hit of hits) {
        const article = document.createElement("article");
        if (hit.claim) article.append(element("strong", hit.claim));
        article.append(element("blockquote", hit.quote || hit.text), element("small", hit.file + " · page " + hit.page + " · passage " + hit.passage));
        output.append(article);
    }
});
action(byId("copy-config"), "click", async () => {
    await navigator.clipboard.writeText(byId("client-json").textContent);
    notice("MCP configuration copied.");
});
action(byId("rotate"), "click", async () => {
    if (!confirm("Replace the current reader key for this workspace?")) return;
    const data = await request(base() + "/reader-key", session.key, "POST");
    byId("key-fields").replaceChildren();
    showKey("New reader key", data.readerKey);
    notice("Reader key rotated. Save the new value.");
});
