# Turnbook

A shift handoff board for customer support and operations teams. When the morning lead goes offline, the evening lead can see which customer cases are blocked, what to do next and who has agreed to take over. Both shifts can reopen the receipt and see exactly what was handed over.

**[Open Turnbook](https://turnbook-web.onrender.com/)** to try the example shift immediately, or sign in to see your teams and incoming handoffs. The free host can take about a minute to wake after an idle period.

![Turnbook example board with a refund queue, a blocked carrier case, their owners and the current shift lead](docs/turnbook-board.webp)

## Try a handoff

Open the app in a browser. The example board works immediately. Choose **Send handoff**, add a shift note, then **Try incoming shift** to walk through pickup. Open **Handoff log** to see the receipt. Example changes last for the current tab.

### Walk through a real handoff with two accounts

Use two browser profiles or put the incoming teammate in a private window. Each signs in with their own username. The same walkthrough is available under **Handoff guide** in the app.

| Who | What to do | What you will see |
| --- | --- | --- |
| Morning lead | Choose **Create team board**, create an account and save the recovery code. Set the team to **Customer Operations** and the board to **Delivery Desk**. | You lead the first shift. **Overview** shows **1 team**, **1 board**, **0 ready for pickup**. |
| Team owner | Ask the evening lead to register. Under **Overview → Team roster**, enter their Turnbook username and choose **Invite to team**. | The evening lead sees an invitation in **Overview → Invitations** and chooses **Join team**. They can see the roster. Their board count starts at zero. |
| Board member | On Delivery Desk, choose **Invite teammate**, pick the evening lead from the team roster and choose **Invite to board**. | The evening lead chooses **Join board** in Overview. Delivery Desk opens and they can read the queue. Invitations expire after 48 hours. |
| Morning lead | Add a case, assign its next action, then choose **Send handoff**. Select the evening lead and write the shift note. | The board freezes the sent snapshot. The sender or board creator can recall it to correct a mistake. |
| Evening lead | Open **Overview → Ready for pickup → Review & pick up**. Read the note and items, then choose **Acknowledge & take lead**. | You become the lead. Open and blocked work carries forward. The pickup disappears from your inbox. Both teammates can see the timestamped receipt under **Handoff log**. |

**Choosing teams and boards.** Keep departments such as Support, Tech, IT or HR as teams for as long as those groups work together. The team owner controls who joins by inviting an existing username. Board members can then invite colleagues from that team to their board. If Sunrisers, Afternoonmatchers and Nightbloomers all handle the same tickets, give them one **Support Queue** board and hand it over at shift change. Create separate boards for separate queues, such as Customer Tickets and Incident Response. A team can have several boards, and an account can belong to several teams. Deleting the last board keeps the team and its roster available for the next queue.

**How the counts work.** A team groups related boards. Boards have their own membership. The team creator can add a second board to Customer Operations using **Create board → Team**. The creator then sees one team and two boards. A teammate invited only to Delivery Desk sees one team and one board. The example board is excluded. Each existing board from an older installation starts in a team of the same name.

**Who can pick up?** A named handoff appears only in that recipient’s pickup inbox. Choose **Next available teammate** to let any other board member claim the shift. The first acknowledgement takes the lead. Members can also choose **Pick up shift** on the board. If a teammate sees zero, check that they joined the correct board and that the current lead has sent the handoff to them or the next available teammate. The visible board and overview refresh every 15 seconds. Reload for an immediate update.

The creator can remove a member or delete a board under **Board settings**. Removing a member revokes board access and unassigns their current work. Completed items remain in the handoff receipt. The log shows the latest 30 receipts.

## Run locally

With Docker Compose and OpenSSL installed, run this command from the repository:

```sh
./scripts/start-turnbook.sh
```

Open [Turnbook on localhost](http://localhost:8080). The script generates local secrets in the ignored `.env.turnbook` file on first launch. Keep that file and the PostgreSQL volume across restarts. Your teammates access a shared HTTPS deployment using the instructions below. You can test local invitations with two browser profiles on one computer.

## Deploy a shared board

1. Create a **Free** Neon project with PostgreSQL 16 in the same region as the web service (the Blueprint uses Virginia). Copy the direct PostgreSQL connection URL from **Connect**. Keep its TLS options.
2. Open the Render Blueprint link below, using a workspace with no payment method for a strict zero-dollar budget. Choose the branch containing `render.yaml`. It declares one **Free** Docker web service. Paste the Neon URL into the secret `WORKSPACE_DATABASE_URL` and apply the plan.
3. Once the deploy is live, open the service’s HTTPS URL. Visit `/health/ready` to confirm database access, then follow the two-account walkthrough above. Share the public HTTPS origin with teammates.
4. To publish a later release, merge it into the linked branch and use **Manual Deploy → Deploy latest commit** in Render. For a custom domain, set `PUBLIC_BASE_URL` to its HTTPS origin.

[Deploy Turnbook to Render](https://render.com/deploy?repo=https://github.com/sivasaikakarla/A2AProtocol) · [Create a Neon project](https://console.neon.tech/)

Render Free sleeps after 15 idle minutes, so the first visit can take about a minute. Free instance hours are shared across the workspace. Neon stores accounts, sessions and receipts across web restarts and has its own storage and compute allowances. A workspace without a payment method can have service suspended when allowances run out. Keep the optional inference key unset for this configuration. [Render Free limits](https://render.com/docs/free) · [Neon Free limits](https://neon.com/docs/introduction/plans)

### Deployment administrator

Open **Sign in → Deployment admin** or visit `/admin/index.html`. Use the username **admin** and the generated **TURNBOOK_ADMIN_PASSWORD** from the web service’s **Environment** tab in Render. Save it in your password manager. This sign-in is separate from teammate registration.

The admin sees tenant-wide totals, every team and board, board members and work items, pending handoffs, recent receipts, and the account directory. **Manage sessions → Sign out all sessions** ends a teammate’s current browser sessions. Sending or acknowledging a shift requires that teammate’s own board session, so receipts identify the person who actually took over. Admin sessions expire after four hours. Rotate the admin password in Render and redeploy to invalidate existing admin sessions.

For a new local installation the start script generates the admin password in the ignored `.env.turnbook` file. On an older installation, add a random 32–128 character `TURNBOOK_ADMIN_PASSWORD` to that file and rerun the start script. Leaving it unset disables administrator login.

For other hosts, use the root Compose stack behind HTTPS. Set `PUBLIC_BASE_URL` to the public origin. The default API binds to loopback port 8080. Bring PostgreSQL with pgvector and set `WORKSPACE_DATABASE_URL` or an Npgsql connection string in `WORKSPACE_DB`. Back up PostgreSQL to retain accounts, sessions and receipts.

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
