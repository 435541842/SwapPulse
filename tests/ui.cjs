const { chromium } = require("playwright-core");
const assert = require("node:assert/strict");
(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.CHROME_PATH || "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
    headless: true, args:["--ignore-certificate-errors-spki-list="+(await Promise.all([5412,5450].map(p=>require("./pin.cjs")(p)))).join(",")],
  });
  const drill=process.argv.includes("--drill");
  let active=false, page;
  try {
    const errors = [];
      page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
    page.on("pageerror", (e) => {
      errors.push(e.message);
      console.log(e);
    });
    page.on("console", (m) => {
      if (m.type() === "error") console.log(m.text());
    });
    page.setDefaultTimeout(105000);
    for (const dir of ['.run','reports']) require('node:fs').mkdirSync(dir, { recursive:true });
    const root="https://127.0.0.1:5412";
    await page.goto(root+"/ops.html");
    await require("./signin.cjs")(page);
    await page.goto(root+"/");
    await page.waitForSelector("#rows button");
    await page.waitForTimeout(1700);
    console.log((await page.locator("footer").innerText()).slice(0, 180));
    await page.screenshot({ path: "reports/dashboard.png" });
    await page.click("#haOpen");
    await page.waitForFunction(()=>document.querySelectorAll("#haRows .haGrid>div.good").length===18 && document.querySelectorAll("#servers > div.good").length===3);
    assert.equal(await page.locator("#haNumber").innerText(),"21 / 21");
    assert.equal(await page.locator("#haRows section").count(),5);
    assert((await page.locator("#haRows").innerText()).includes("同步备库"));
    await page.waitForFunction(()=>document.querySelectorAll("#servers .distribution").length===3 && [...document.querySelectorAll("#servers .distribution small")].every(el=>el.textContent==="备用 4 / 4 条"));
    await page.screenshot({path:"reports/ha.png"});
    await page.click("#haClose");
    await page.click("#results");
    const info = () => page.evaluate(() => fetch("/api/overview").then((r) => r.json()));
    const before = await info();
    console.log("ready", before.speed, before.fleet.connected, before.pipe.workers);
    // 可以在上次浏览器中途退出时核对原批次，避免重复发令。
    const current = process.argv.includes("--current");
    assert(!(drill && current));
    if (drill) {
      await page.click("#drill");
      active=true;
      await page.waitForFunction(()=>document.querySelector("#drillState").textContent.includes("接管全部站点") &&
          !document.querySelector("#burst").disabled);
      assert.equal((await info()).topology.readyGateways,1);
    }
    let wanted = before.fleet.test;
    if (!current) {
      const request = page.waitForResponse((r) => r.url().endsWith("/api/simulation"));
      await page.click("#burst");
      wanted = await (await request).json();
    }
    assert(wanted.run);

    await page.waitForFunction(
      (key) =>
        document.querySelector("#runKey").innerText.includes("全部入库") &&
        document.querySelector("#runKey").innerText.includes(key),
      wanted.run.slice(0, 8),
    );
    await page.waitForFunction(() => document.querySelector("#proof").innerText.includes("账本已核对"));
    const t = (await info()).fleet.test;
    assert.equal(t.run, wanted.run);
    assert.equal(await page.locator("#fleetNodes > div").count(), 4);
    assert.equal(await page.locator("#gateNodes .up").count(), drill ? 1 : 2);
    assert.equal(await page.locator("#confirmed").innerText(), "9,873");
    const rows = await page.evaluate((id) => fetch("/api/batches/" + id).then((r) => r.json()), t.run);
    console.log("verified", t, rows);
    assert.equal(rows.uniqueIds, 9873);
    assert.equal(rows.rows, 9873);
    assert.equal(rows.stations, 9873);
    assert.equal(t.confirmed, 9873);
    require("node:fs").writeFileSync("reports/ui.json", JSON.stringify({ client: t, ledger: rows }, null, 2));
    assert(rows.lastWriteMs <= t.lastReceiptUtcMs + 1 || t.clockDriftMs >= 50);
    await page.waitForTimeout(600);
    await page.screenshot({ path: drill ? "reports/takeover.png" : "reports/control.png" });
    if (drill) {
      assert.deepEqual(rows.gateways,[9873,0]);
      await page.click("#drill");
      await page.waitForFunction(()=>document.querySelectorAll("#gateNodes .up").length===2);
      active=false;
      await page.screenshot({path:"reports/control.png"});
    }
    await page.click("#closeModal");
    await page.waitForTimeout(2300);
    await page.screenshot({ path: "reports/dashboard.png" });
    await page.click("#history");
    await page.waitForSelector("#records details");
    assert((await page.locator("#records summary").first().innerText()).includes(t.run.slice(0,8)));
    const detailCount=await page.locator("#records details").count();
    const download=page.waitForEvent("download");
    await page.click("#download");
    await (await download).saveAs("reports/history.csv");
    const csv=require("node:fs").readFileSync("reports/history.csv","utf8").trim().split(/\r?\n/);
    assert.equal(csv.length,detailCount+1);
    assert.ok(csv[1].startsWith(t.run+","));
    assert.deepEqual(csv[1].split(",").slice(2,7).map(Number),[9873,...rows.gateways,4936,4937]);
    console.log("CSV rows",detailCount);
    await page.screenshot({path:"reports/history.png"});
    await page.click("#closeArchive");
    await page.click("#layers button:last-child");
    await page.click("#period button:last-child");
    await page.locator("#ranks button").first().click();
    await page.waitForSelector("#info");
    await page.click("#closeInfo");
    await page.locator("#rows button").first().click();
    assert.ok((await page.locator("#info").innerText()).includes("站点编号"));
    for (const [width, height] of [
      [1280, 720],
      [390, 844],
    ]) {
      await page.setViewportSize({ width, height });
      await page.waitForTimeout(400);
      console.log(
        width,
        await page.evaluate(() => [
          document.body.scrollWidth,
          document.body.scrollHeight,
          [...document.querySelectorAll(".panel")].map((a) => a.scrollWidth - a.clientWidth),
        ]),
      );
      assert.ok(await page.evaluate(() => document.body.scrollWidth <= innerWidth + 1));
      await page.screenshot({ path: ".run/" + width + ".png", fullPage: true });
      if (width === 390) {
        await page.click("#haOpen");
        assert.ok(await page.locator("#haPanel").evaluate(e=>e.scrollWidth<=e.clientWidth+1));
        await page.screenshot({path:"reports/mobile-ha.png"});
        await page.click("#haClose");
        await page.click("#control");
        assert.ok(await page.locator("#modal").evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
        await page.screenshot({ path: ".run/mobile-control.png" });
        await page.click("#closeModal");
        await page.click("#history");
        await page.waitForSelector("#records details");
        assert.ok(await page.locator("#archive").evaluate((el)=>el.scrollWidth <= el.clientWidth+1));
        await page.screenshot({path:".run/mobile-history.png"});
      }
    }
    assert.deepEqual(errors, []);
  } finally {
    if(page) await page.evaluate(async active=>{
      const post=(p,data)=>fetch("/api/"+p,{method:"POST",headers:{"X-Swap-Intent":"control","Content-Type":"application/json"},body:JSON.stringify(data)});
      if(active)await post("simulation",{action:"resumeGate"});
      await post("ops/logout",{});
    },active).catch(()=>{});
    await browser.close();
  }
})();
