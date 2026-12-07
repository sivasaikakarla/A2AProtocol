import { strict as assert } from "node:assert";
import { randomBytes } from "node:crypto";
import { chromium } from "playwright-core";

const base = process.argv[2];
if (!base) throw Error("Pass the origin of a disposable Turnbook deployment.");
const browser = await chromium.launch({ channel: "chrome", headless: true });
const suffix = randomBytes(4).toString("hex");
const outgoing = "lead_" + suffix, incoming = "next_" + suffix;
const password = randomBytes(20).toString("hex");

async function createAccount(page, handle) {
    await page.getByLabel("Username", { exact:true }).fill(handle);
    await page.getByLabel("Password", { exact:true }).fill(password);
    await page.getByRole("button", { name:"Create account", exact:true }).click();
    await page.getByRole("button", { name:"I saved it · Continue" }).click();
}

try {
    const first = await browser.newContext({ viewport:{width:1370,height:900} });
    const second = await browser.newContext({ viewport:{width:390,height:844} });
    const a = await first.newPage(), b = await second.newPage();
    const errors = [];
    for (const p of [a,b]) p.on("pageerror", e => errors.push(e.message));

    await a.goto(base);
    await a.getByRole("heading", { name:"Work queue" }).waitFor();
    if (process.env.BOARD_SCREENSHOT) await a.screenshot({path:process.env.BOARD_SCREENSHOT});
    await a.locator("main").getByRole("button", { name:"Create team board" }).click();
    await createAccount(a, outgoing);
    await a.getByLabel("Team or desk name").fill("Customer operations");
    await a.getByRole("button", { name:"Create board",exact:true }).click();

    await a.getByRole("button", { name:"Invite teammate" }).click();
    await a.getByRole("button", { name:"Create invite link" }).click();
    const invite = await a.getByLabel("Single-use team link").inputValue();
    await a.getByRole("button", { name:"Close dialog" }).click();
    await b.goto(invite);
    await createAccount(b, incoming);
    await b.getByRole("button", { name:"Join board",exact:true }).click();
    await b.getByRole("heading", { name:"Work queue" }).waitFor();
    await a.reload();

    await a.getByRole("button", { name:"Add item" }).click();
    await a.getByLabel("What needs attention?").fill("Confirm carrier response");
    await a.getByLabel("Next action").fill("Check the tracking message.");
    await a.getByLabel("Owner", {exact:true}).selectOption(incoming);
    await a.getByRole("button", {name:"Save item"}).click();
    await a.getByRole("button", {name:"Send handoff →"}).click();
    await a.getByLabel("Incoming lead").selectOption(incoming);
    await a.getByLabel("What should the next shift know?").fill("The carrier case is still open.");
    await a.locator("dialog").getByRole("button",{name:"Send handoff",exact:true}).click();
    await a.getByRole("heading", {name:"Awaiting pickup from @"+incoming}).waitFor();

    await b.reload();
    await b.getByRole("button",{name:"Pick up shift",exact:true}).click();
    await b.getByRole("button",{name:"Acknowledge & take lead"}).click();
    await b.getByRole("heading",{name:"@"+incoming+" is on shift"}).waitFor();
    assert(await b.getByRole("button",{name:/Confirm carrier response/}).isVisible());
    await b.getByRole("button",{name:"Handoff log"}).click();
    await b.locator(".history").first().click();
    await b.getByRole("heading",{name:"Handoff receipt"}).waitFor();
    assert(await b.getByText("The carrier case is still open.",{exact:true}).isVisible());
    assert(await b.evaluate(()=>document.documentElement.scrollWidth <= innerWidth));
    assert.deepEqual(errors,[]);
    console.log("Passed two-browser signup, invitation, assignment, handoff, mobile pickup and receipt.");
} finally { await browser.close(); }
