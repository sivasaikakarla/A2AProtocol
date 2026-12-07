# Fieldnotes

Give an AI client a private collection of documents to work with. Upload a support handbook, product spec or on-call runbook, then copy one JSON configuration to connect VS Code to that workspace over Streamable HTTP MCP. A browser console and REST API use the same workspace.

![Fieldnotes CI](https://github.com/sivasaikakarla/A2AProtocol/actions/workflows/ci.yml/badge.svg)

## Deploy on Render

1. Create a **Blueprint** from this repository. Choose the branch containing `render.yaml`. Review the paid web service and PostgreSQL plans before applying.
2. Open the **turnbook-web** service. To enable hybrid vector retrieval and the two research agents, add `NVIDIA_API_KEY` as a secret and redeploy **before uploading**. Without a key, full-text search and MCP work immediately.
3. Copy the generated `WORKSPACE_PROVISION_KEY` from the service environment. Open `/workspace/index.html` on the service URL, choose **Create workspace**, and enter that key. Save the workspace ID and both access keys in your password manager. Issue a workspace to each team and keep the provisioning key with the operator.
4. Upload a document and search for a phrase it contains. Copy the displayed JSON into `.vscode/mcp.json`. Start the server from VS Code and enter the **reader key** at the prompt. Ask your agent to search the workspace and cite the filename, page and passage.

The Blueprint uses the service’s HTTPS URL and an internal database connection. For a custom domain, set `PUBLIC_BASE_URL` to its HTTPS origin. [Render Blueprint reference](https://render.com/docs/blueprint-spec) · [VS Code MCP configuration](https://code.visualstudio.com/docs/agent-customization/mcp-servers)

## Run with Docker Compose

From the repository root, generate two secrets in your shell. Save them in your deployment’s secret manager for subsequent restarts.

```sh
export WORKSPACE_PROVISION_KEY="$(openssl rand -hex 32)"
export WORKSPACE_DB_PASSWORD="$(openssl rand -hex 32)"
# Optional: supply NVIDIA_API_KEY from your secret manager before indexing.
docker compose up -d --build
curl --fail http://localhost:8080/health/ready
```

Open [the local document console](http://localhost:8080/workspace/index.html). Enter the provisioning key you generated to create a workspace. Compose binds the API to loopback and keeps PostgreSQL on an internal network. For a server deployment, put an HTTPS reverse proxy in front of port 8080 and set `PUBLIC_BASE_URL`. If you change `WORKSPACE_PORT`, set the matching public URL. The database persists in the `documents` volume. Back up that database to retain passages, embeddings and workspace access.

## Try the API

The following Bash example uses `curl` and `jq`. It uploads a synthetic runbook and retrieves its source passage. Set `BASE` to your service’s HTTPS origin for a remote deployment.

```bash
BASE=http://localhost:8080
SPACE=$(curl --fail-with-body -sS -X POST "$BASE/v1/workspaces" \
  -H "Authorization: Bearer $WORKSPACE_PROVISION_KEY")
W="$BASE/v1/workspaces/$(jq -r .id <<<"$SPACE")"
OWNER=$(jq -r .ownerKey <<<"$SPACE")
READER=$(jq -r .readerKey <<<"$SPACE")

curl --fail-with-body -sS "$W/documents?filename=oncall.md" \
  -H "Authorization: Bearer $OWNER" -H 'Content-Type: text/markdown' \
  --data-binary 'Pager escalation begins after twelve minutes.'
curl --fail-with-body -sS "$W/search" -H "Authorization: Bearer $READER" \
  --json '{"query":"When does pager escalation begin?"}'
jq .mcp <<<"$SPACE"
```

The MCP endpoint is `$W/mcp`. Clients that support remote Streamable HTTP and custom authorization headers can use this URL with `Authorization: Bearer <reader key>`. The generated VS Code snippet prompts for the secret. Other clients have their own configuration formats.

### Research with two agents

Call `POST $W/research` with the same query body, select **Research answer** in the console, or invoke the `research_documents` MCP tool. The retrieval researcher proposes a second search. The service retrieves passages for both queries using PostgreSQL full-text and pgvector cosine rankings. The evidence reviewer writes findings against those passages. The server verifies that every returned quote occurs in its cited passage and attaches the stored document ID, filename, page and passage number. If no supporting quote survives, the response is `insufficient_evidence`. Claims are model-generated and can be checked against the returned quotes.

When NVIDIA is enabled, document passages and queries go to its embedding API. Research also sends the question and selected passages to its chat API. The host pays any applicable provider charges. With inference disabled, uploaded text and searches stay on the service and its database. Your connected AI client receives the passages it requests. [NVIDIA API access](https://build.nvidia.com/)

## API reference

All workspace paths below are relative to `/v1/workspaces/{id}`. The owner key grants management and read access. Each reader key is scoped to one workspace.

| Method and path | Key | Result |
| --- | --- | --- |
| `POST /v1/workspaces` (absolute) | Provisioning | Workspace ID, owner key, reader key and MCP configuration |
| `GET /connection` | Reader | Client configuration and enabled features |
| `POST /documents?filename=...` | Owner | Index the raw request body. Returns 201 on first upload and 200 for identical bytes |
| `GET /documents` | Reader | Indexed file IDs, names and passage counts |
| `DELETE /documents/{documentId}` | Owner | Delete the file’s passages and vectors |
| `POST /search` | Reader | Up to six ranked source passages for `{"query":"..."}` |
| `POST /research` | Reader | Findings with exact source quotations. Requires server-side inference |
| `POST /reader-key` | Owner | Replace the reader key. The previous key loses access on subsequent requests |
| `DELETE /v1/workspaces/{id}` (absolute) | Owner | Delete the workspace and all its indexed data |
| `POST /mcp` | Reader | MCP tools `list_documents`, `search_documents`, `research_documents` |

A workspace holds up to 100 documents. Each upload accepts up to 4 MiB, 100 pages and 120,000 extracted characters. Text and Markdown must be UTF-8. PDF page numbers refer to the original file. Apply OCR to scanned pages first. Text files normally cite page 1. The service stores extracted passages and their metadata. It discards the source upload after indexing. Identical uploads in one workspace return the existing ID. Different bytes create a new document, even with the same name.

Requests are limited to 60 per minute per authenticated workspace per service instance, with a concurrency cap of 16 active requests per instance. A saturated service returns HTTP 429. Ingestion commits the document and its vectors together. Provider failures can be retried with the same bytes. Deleting a workspace revokes both keys. Store the owner key when the workspace is created.

## Configuration and operation

| Setting | Purpose |
| --- | --- |
| `WORKSPACE_PROVISION_KEY` | Operator secret of 32–512 characters. Rotate in the host environment and restart |
| `PUBLIC_BASE_URL` | Canonical origin for the snippet and browser requests. Defaults to `RENDER_EXTERNAL_URL` on Render |
| `WORKSPACE_DB` | Npgsql connection string for an existing PostgreSQL database with pgvector available |
| `WORKSPACE_DATABASE_URL` | PostgreSQL URL as supplied by Render. Compose supplies `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGPASSWORD` instead |
| `NVIDIA_API_KEY` | Enables 1,024-dimensional passage/query embeddings and server-side research |
| `NVIDIA_CHAT_MODEL`, `NVIDIA_EMBEDDING_MODEL` | Override the NIM model IDs. Use a compatible 1,024-dimensional embedding model |

Enable inference before the first upload for a fully vectorized collection. If you enable inference later or switch embedding models, old documents remain full-text searchable. To regenerate their vectors, delete and re-upload the originals. Keep the originals in your own document storage. Check readiness at `GET /health/ready`, which queries the workspace schema.

The hosted Docker image starts with `SERVICE_MODE=workspace`. The original filings application has its own development Compose file and setup guide. [Financial filings demo](FILINGS_DEMO.md) · [MIT license](../LICENSE)
