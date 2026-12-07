# Turnbook

A shift handoff board for customer support and operations teams. When the morning lead goes offline, the evening lead can see which customer cases are blocked, what to do next and who has agreed to take over. Both shifts can reopen the receipt and see exactly what was handed over.

![Turnbook example board with a refund queue, a blocked carrier case, their owners and the current shift lead](docs/turnbook-board.webp)

## Try a handoff

Open the app in a browser. The example board works immediately. Choose **Send handoff**, add a shift note, then **Try incoming shift** to walk through pickup. Open **Handoff log** to see the receipt. Example changes last for the current tab.

For your team:

1. Choose **Create team board**, create a username and password, and save the recovery code. Name your board after your team or desk.
2. Choose **Invite teammate**. Send the single-use link to your colleague. They sign in or create their own account to join. Each invitation is valid for 48 hours. Generating a new link replaces the previous unused one.
3. Add items with the next action, owner, priority and status. Anyone on the team can update the queue while a shift is active.
4. The current lead chooses **Send handoff**, writes a note and selects the incoming teammate. The queue is frozen while the handoff awaits pickup. The sender or board creator can recall it to make a correction.
5. The incoming teammate chooses **Pick up shift**. Open and blocked items carry forward with their owners. Completed items stay in the timestamped receipt. The log shows the latest 30 receipts.

The board refreshes every 15 seconds while it is visible. Conflicting edits prompt a refresh. The creator can remove a teammate or delete a board from **Team settings**. Removing a teammate revokes board access and unassigns their current work. Historical receipts preserve the original handoff.

## Run locally

With Docker Compose and OpenSSL installed, run this command from the repository:

```sh
./scripts/start-turnbook.sh
```

Open [Turnbook on localhost](http://localhost:8080). The script generates local secrets in the ignored `.env.turnbook` file on first launch. Keep that file and the PostgreSQL volume across restarts. Your teammates access a shared HTTPS deployment using the instructions below. Loopback invite links are for testing with two browsers on one computer.

## Deploy a shared board

[Deploy Turnbook to Render](https://render.com/deploy?repo=https://github.com/sivasaikakarla/A2AProtocol)

Review the paid web service and private PostgreSQL instance listed in the Blueprint, then confirm in your Render account. After the health check passes, open the web service URL and create your first team board. The same HTTPS origin serves the UI and API. For a custom domain, set `PUBLIC_BASE_URL` to its HTTPS origin. Subsequent releases can be deployed manually from Render.

For another host, run the root Compose stack behind an HTTPS reverse proxy and set `PUBLIC_BASE_URL` to the public origin. The default API binding is `127.0.0.1:8080`. For an external database, the app accepts an Npgsql connection string in `WORKSPACE_DB` and requires the pgvector extension used by the optional document service. The health endpoint is `GET /health/ready`. Back up PostgreSQL to retain accounts, team membership, the queue and handoff receipts.

## Optional AI drafting

Set `NVIDIA_API_KEY` in the web service environment and redeploy to enable **Review shift notes** on team boards. With Compose, export the key before running the start script. The ordinary shift workflow works without a model key.

An intake agent extracts proposed work items from the notes you submit. A second agent checks the candidates against those notes and rejects unsupported or completed work. The UI shows the supporting quotation for each suggestion. Pick and edit the items before adding them to the queue. Drafting sends the submitted notes to NVIDIA. The server limits attempts to five per board and forty across the deployment per UTC day.

## Accounts and storage

Turnbook uses usernames, hashed passwords and 30-day HTTP-only sessions. Account recovery uses the code shown at signup. Resetting a password rotates the recovery code and signs out previous sessions. Each board has private membership. A browser session can belong to several boards.

## Development

The hosted app uses ASP.NET Core 10, PostgreSQL and a browser UI served by the same process. CI builds the release image, runs the .NET suites, and exercises handoff workflows through HTTP and two separate Chrome sessions. To run the handoff tests against a **disposable** local deployment:

```sh
python3 tests/handoffs/smoke.py http://localhost:8080
npm ci --prefix tests/handoffs --ignore-scripts
node tests/handoffs/browser.mjs http://localhost:8080
```

The browser test requires Chrome. Both tests create accounts and boards. The inference test in CI uses a deterministic provider fixture.

The repository also includes the optional developer document API and the original financial filings demo. [Document API and MCP guide](docs/DOCUMENT_WORKSPACES.md) · [Filings demo](docs/FILINGS_DEMO.md) · [MIT license](LICENSE)
