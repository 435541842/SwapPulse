const {chromium}=require("playwright-core"),fs=require("node:fs"),assert=require("node:assert/strict"),pin=require("./pin.cjs");
(async()=>{
  console.log('Checking local certificate and browser');
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||"/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",headless:true,args:["--disable-gpu","--ignore-certificate-errors-spki-list="+(await Promise.all([pin(),pin(5450)])).join(",")]});
  try{
    const page=await browser.newPage({viewport:{width:1440,height:1000}});
    const errors=[];page.on("pageerror",e=>errors.push(e.message));
    page.setDefaultTimeout(15000);
    console.log('Checking HTTP page');
    await page.goto("http://127.0.0.1:5410/ops.html");
    await page.waitForSelector("progress");assert(await page.locator("#login").isHidden());
    await page.click("#tls");
    console.log("Checking HTTPS");
    await require("./signin.cjs")(page);
    await page.waitForSelector("#audit .row");
    console.log("Admin authenticated");
    await page.click("#check");
    await page.waitForSelector("#ledger b");
    await page.waitForSelector("#delivery:not(:empty)");
    await page.click("#device button");await page.waitForSelector("#toggle");
    await page.waitForSelector("#orders .row");
    await page.waitForSelector("#months .row");
    await page.fill("#site","1");await page.click("#search button");
    await page.waitForFunction(()=>[...document.querySelectorAll("#orders .row>span:first-child")].every(n=>n.textContent==="#1")&&document.querySelector("#orders .row")!=null);
    await page.fill("#site","");await page.click("#search button");
    await page.waitForFunction(()=>document.querySelectorAll("#orders .row").length===60);
    await page.screenshot({path:"reports/ops.png",fullPage:true});
    await page.setViewportSize({width:390,height:850});
    assert(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1));
    await page.screenshot({path:"reports/ops-mobile.png",fullPage:true});
    await page.goto("https://127.0.0.1:5413/ops.html");
    await page.waitForSelector("#audit .row");await page.click("#out");
    await page.waitForSelector("#login a");assert(await page.locator("#audit").isHidden());
    assert.deepEqual(errors,[]);
    console.log("PASS HTTP read-only, HTTPS sign-in, admin, ledger, device lookup, mobile width, shared sign-out");
  }finally{await browser.close()}
})().catch(e=>{console.error(e.message);process.exitCode=1});
