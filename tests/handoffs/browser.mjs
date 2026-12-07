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
    const ai = await first.newPage();
    await ai.addInitScript(()=>Object.defineProperty(window,"LanguageModel",{configurable:true,value:undefined}));
    await ai.goto(new URL("/#ai",base).href);
    await ai.getByText(/On-device AI is unavailable/).waitFor();
    await ai.getByRole("button",{name:"Review sample draft"}).click();
    await ai.getByRole("heading",{name:"Sample AI draft"}).waitFor();
    await ai.close();

    // Exercise both on-device agent sessions without downloading a model in CI.
    const device = await first.newPage();
    await device.addInitScript(()=>{
        const note = "Check the carrier response at 16:00.";
        const fixture = {
            availability:async()=>"downloadable",
            create:async({initialPrompts})=>({
                destroy(){},
                prompt:async()=>JSON.stringify({items:initialPrompts[0].content.startsWith("Extract") ? [
                    {title:"Check carrier",next:note,quote:note},
                    {title:"Invented action",next:"Call tomorrow",quote:"A fabricated quote."},
                    {title:"Completed work",next:"",quote:"Refund sent."}
                ] : [{index:0,keep:true},{index:1,keep:false}]})
            })
        };
        Object.defineProperty(window,"LanguageModel",{configurable:true,value:fixture});
    });
    await device.goto(new URL("/#ai",base).href);
    await device.getByRole("textbox",{name:"Shift notes",exact:true}).fill("Refund sent. Check the carrier response at 16:00.");
    await device.getByRole("button",{name:"Download model & draft"}).click();
    await device.getByRole("heading",{name:"Review draft"}).waitFor();
    assert.equal(await device.locator(".proposal").count(),1);
    assert.equal(await device.getByLabel("Title",{exact:true}).inputValue(),"Check carrier");
    await device.getByRole("button",{name:"Add selected items"}).click();
    await device.getByRole("button",{name:/Check carrier/}).waitFor();
    await device.close();
    await a.locator("main").getByRole("button", { name:"Create team board" }).click();
    await createAccount(a, outgoing);
    await a.getByLabel("New team name").fill("Customer operations");
    await a.getByLabel("Board name",{exact:true}).fill("Delivery desk");
    await a.locator("dialog").getByRole("button", { name:"Create board",exact:true }).click();

    await b.goto(base);
    await b.getByRole("button",{name:"Sign in",exact:true}).click();
    await b.getByRole("button",{name:"Create account",exact:true}).click();
    await createAccount(b, incoming);
    await b.getByRole("heading",{name:"Your overview"}).waitFor();
    await a.getByRole("button",{name:"Invite teammate"}).click();
    await a.getByRole("button",{name:"Team roster"}).click();
    await a.getByLabel("Teammate’s Turnbook username").fill(incoming);
    await a.getByRole("button",{name:"Invite to team"}).click();
    await a.getByText(/Invitation sent/).waitFor();
    await b.reload();
    await b.getByRole("button",{name:"Join team",exact:true}).click();
    await b.getByText(/You joined the team/).waitFor();
    assert.deepEqual(await b.locator(".metrics strong").allTextContents(),["1","0","0"]);
    await a.getByRole("button",{name:"Invite teammate"}).click();
    await a.getByLabel("Teammate",{exact:true}).selectOption(incoming);
    await a.getByRole("button",{name:"Invite to board"}).click();
    await a.locator("dialog").waitFor({state:"hidden"});
    await b.reload();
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

    await a.getByRole("button",{name:"Overview",exact:true}).click();
    await a.locator("main").getByRole("button",{name:"Create board",exact:true}).click();
    await a.getByLabel("Board name",{exact:true}).fill("Private returns desk");
    await a.locator("dialog").getByRole("button",{name:"Create board",exact:true}).click();
    await a.getByRole("heading",{name:"Work queue"}).waitFor();
    await a.goto(base);
    await a.getByRole("heading",{name:"Your overview"}).waitFor();
    assert.deepEqual(await a.locator(".metrics strong").allTextContents(),["1","2","0"]);

    await b.goto(base);
    await b.getByRole("heading",{name:"Your overview"}).waitFor();
    assert.deepEqual(await b.locator(".metrics strong").allTextContents(),["1","1","1"]);
    assert.equal(await b.getByText("Private returns desk",{exact:true}).count(),0);
    await b.getByRole("button",{name:"Review & pick up",exact:true}).click();
    await b.getByRole("button",{name:"Acknowledge & take lead"}).click();
    await b.getByRole("heading",{name:"@"+incoming+" is on shift"}).waitFor();
    assert(await b.getByRole("button",{name:/Confirm carrier response/}).isVisible());
    await b.getByRole("button",{name:"Handoff log"}).click();
    await b.locator(".history").first().click();
    await b.getByRole("heading",{name:"Handoff receipt"}).waitFor();
    assert(await b.getByText("The carrier case is still open.",{exact:true}).isVisible());
    assert(await b.evaluate(()=>document.documentElement.scrollWidth <= innerWidth));
    await b.getByRole("button",{name:"Close dialog"}).click();
    await b.getByRole("button",{name:"Overview",exact:true}).click();
    await b.getByRole("heading",{name:"Your overview"}).waitFor();
    assert.deepEqual(await b.locator(".metrics strong").allTextContents(),["1","1","0"]);
    if (process.env.TURNBOOK_ADMIN_PASSWORD) {
        const operator = await browser.newContext();
        const admin = await operator.newPage();
        await admin.goto(new URL("/admin/index.html",base).href);
        await admin.getByLabel("Admin username").fill("admin");
        await admin.getByLabel("Admin password").fill(process.env.TURNBOOK_ADMIN_PASSWORD);
        await admin.getByRole("button",{name:"Sign in to admin"}).click();
        await admin.getByRole("heading",{name:"Boards by team"}).waitFor();
        await admin.getByRole("button",{name:"Inspect board"}).first().click();
        await admin.getByRole("heading",{name:"Current queue"}).waitFor();
        await admin.getByRole("button",{name:"Close dialog"}).click();
        await admin.getByRole("button",{name:"Sign out of admin"}).click();
        await admin.getByLabel("Admin password").waitFor();
        await operator.close();
    }
    assert.deepEqual(errors,[]);
    console.log("Passed two-browser signup, invitation, assignment, handoff, mobile pickup and receipt.");
} finally { await browser.close(); }
