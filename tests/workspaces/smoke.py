"""Exercise a running Fieldnotes deployment. Only test-created workspaces are modified."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
import os
from urllib.error import HTTPError
from urllib.request import Request, urlopen


def call(url, method="GET", key=None, data=None, status=200, headers=None):
    fields = dict(headers or {})
    if key:
        fields["Authorization"] = f"Bearer {key}"
    if isinstance(data, dict):
        fields["Content-Type"] = "application/json"
        data = json.dumps(data).encode()
    request = Request(url, method=method, data=data, headers=fields)
    try:
        response = urlopen(request, timeout=150)
    except HTTPError as error:
        response = error
    with response:
        body = response.read()
        allowed = (status,) if isinstance(status, int) else status
        # Assertion failures must never print provisioning responses or bearer keys.
        assert response.status in allowed, f"{method} {url} returned {response.status}, expected {allowed}"
        if response.headers.get_content_type() == "text/event-stream":
            return json.loads(next(line[6:] for line in body.splitlines() if line.startswith(b"data: ")))
        if body and "json" in response.headers.get_content_type():
            return json.loads(body)
        return body


def pdf():
    # Two real PDF pages with independent page content streams.
    objects = [
        b"<< /Type /Catalog /Pages 2 0 R >>",
        b"<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>",
    ]
    for stream in (6, 7):
        objects.append(f"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents {stream} 0 R >>".encode())
    objects.append(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
    for sentence in ("Cover sheet.", "Pager escalation begins after twelve minutes."):
        stream = f"BT /F1 12 Tf 50 700 Td ({sentence}) Tj ET".encode()
        objects.append(f"<< /Length {len(stream)} >>\nstream\n".encode() + stream + b"\nendstream")
    out = bytearray(b"%PDF-1.4\n")
    offsets = [0]
    for i, obj in enumerate(objects, 1):
        offsets.append(len(out))
        out.extend(f"{i} 0 obj\n".encode() + obj + b"\nendobj\n")
    xref = len(out)
    out.extend(f"xref\n0 {len(offsets)}\n0000000000 65535 f \n".encode())
    for offset in offsets[1:]:
        out.extend(f"{offset:010d} 00000 n \n".encode())
    out.extend(f"trailer\n<< /Size {len(offsets)} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF".encode())
    return bytes(out)


def run(base, fixture):
    root = base.rstrip("/") + "/v1/workspaces"
    provision = os.environ["WORKSPACE_PROVISION_KEY"]
    call(root, "POST", status=401)
    call(base + "/health/ready")
    call(base + "/auth/token", "POST", status=404)
    call(base + "/mcp", "POST", status=404)
    assert b"Fieldnotes" in call(base + "/workspace/index.html")
    with ExitStack() as cleanup:
        def create():
            space = call(root, "POST", provision, status=201)
            url = root + "/" + space["id"]
            cleanup.callback(call, url, "DELETE", space["ownerKey"], status=204)
            return space, url

        space, url = create()
        other, other_url = create()
        owner, reader = space["ownerKey"], space["readerKey"]
        config = call(url + "/connection", key=reader)
        assert config["mcp"] == space["mcp"]
        assert config["mcp"]["servers"]["documents"]["url"] == url + "/mcp"
        assert not config["canManage"] and call(url + "/connection", key=owner)["canManage"]
        assert reader not in json.dumps(space["mcp"])
        call(url + "/documents", key=other["readerKey"], status=401)
        call(url + "/documents?filename=no.txt", "POST", reader, b"private", 401)
        call(url + "/documents?filename=no.txt", "POST", owner, b"\xff", 422)
        call(url + "/documents?filename=no.pdf", "POST", owner, b"no PDF", 422)
        call(url + "/documents?filename=no.jpg", "POST", owner, b"data", 415)
        # Kestrel rejects oversized Content-Length before reading the upload.
        call(url + "/documents?filename=no.txt", "POST", owner, b"x", 413,
             {"Content-Length": str(4 * 1024 * 1024 + 1)})
        assert call(url + "/documents", key=reader) == []

        upload = url + "/documents?filename=runbook.pdf"
        with ThreadPoolExecutor(max_workers=2) as pool:
            copies = list(pool.map(lambda _: call(upload, "POST", owner, pdf(), (200, 201)), range(2)))
        assert copies[0] == copies[1] and copies[0]["passages"] == 2
        assert len(call(url + "/documents", key=reader)) == 1
        sentence = "Pager escalation begins after twelve minutes."
        query = {"query": "When does pager escalation begin?"}
        matches = call(url + "/search", "POST", reader, query)
        assert any(p["text"] == sentence and p["page"] == 2 for p in matches)
        assert call(other_url + "/search", "POST", other["readerKey"], query) == []
        call(other_url + "/documents/" + copies[0]["id"], "DELETE", other["ownerKey"], status=404)
        call(url + "/search", "POST", reader, {"query": ""}, 400)

        headers = {"Accept": "application/json, text/event-stream", "MCP-Protocol-Version": "2025-11-25"}
        def rpc(method, params, key=reader, status=200):
            return call(url + "/mcp", "POST", key, {"jsonrpc": "2.0", "id": 1, "method": method, "params": params}, status, headers)

        init = rpc("initialize", {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "1"}})
        assert init["result"]["protocolVersion"] == "2025-11-25"
        call(url + "/mcp", "POST", reader, {"jsonrpc": "2.0", "method": "notifications/initialized"}, 202, headers)
        assert {t["name"] for t in rpc("tools/list", {})["result"]["tools"]} == {"list_documents", "search_documents", "research_documents"}
        rpc("tools/list", {}, other["readerKey"], 401)
        result = rpc("tools/call", {"name": "search_documents", "arguments": query})["result"]
        assert json.loads(result["content"][0]["text"]) == matches
        if fixture:
            assert config["researchEnabled"]
            # No shared terms: this result can only come from a stored pgvector embedding.
            assert call(url + "/search", "POST", reader, {"query": "zirconium"}, 200)
            answer = rpc("tools/call", {"name": "research_documents", "arguments": query})["result"]
            brief = json.loads(answer["content"][0]["text"])
            assert brief["status"] == "answered" and len(brief["findings"]) == 1
            finding = brief["findings"][0]
            assert finding["quote"] == sentence and finding["page"] == 2 and finding["documentId"] == copies[0]["id"]
            rejected = call(url + "/research", "POST", reader, {"query": "unsupported evidence"})
            assert rejected == {"status": "insufficient_evidence", "findings": []}
            call(url + "/documents?filename=retry.txt", "POST", owner, b"simulate embedding failure", 502)
            assert len(call(url + "/documents", key=reader)) == 1
        elif not config["researchEnabled"]:
            call(url + "/research", "POST", reader, query, 503)

        rotated = call(url + "/reader-key", "POST", owner)["readerKey"]
        rpc("tools/list", {}, reader, 401)
        rpc("tools/list", {}, rotated)
        call(url + "/documents/" + copies[0]["id"], "DELETE", owner, status=204)
        assert call(url + "/search", "POST", rotated, query) == []
    call(url + "/documents", key=owner, status=401)
    print("Passed workspace lifecycle, PDF citations, concurrent upload, tenant isolation, MCP and key rotation.")
    if fixture:
        print("Passed researcher handoff, reviewer quote validation and failed-ingestion rollback.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base", help="Public service origin")
    parser.add_argument("--fixture", action="store_true", help="Check deterministic inference with provider.py")
    args = parser.parse_args()
    run(args.base.rstrip("/"), args.fixture)
