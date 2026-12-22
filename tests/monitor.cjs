// 在本机 Chrome 检查大屏入口、流水瀑布图、Grafana 的真实面板和告警收件箱。
const {chromium}=require("playwright-core");
const assert=require("node:assert/strict"),fs=require("node:fs");
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||"/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",headless:true,args:["--disable-gpu","--renderer-process-limit=2"]});
 try {
  const page=await browser.newPage({viewport:{width:1440,height:1000}});
  page.setDefaultTimeout(45000);
  const errors=[];
  page.on("pageerror",e=>errors.push(e.message));
  page.on("response",r=>{if(r.status()>=400) console.log('http',r.status(),new URL(r.url()).pathname.slice(0,105))});
  const root="http://127.0.0.1:5410";
  const data=JSON.parse(fs.readFileSync("reports/monitor.json"));
  await page.goto(root);
  await page.waitForSelector("#rows button");
  assert.equal(await page.locator("a.tag").getAttribute("href"),"/monitor.html");
  await page.screenshot({path:"reports/dashboard.png"});
  await page.goto(root+"/monitor.html");
  await page.locator("#id").fill(data.trace.id);
  await page.click("button[type=submit]");
  await page.waitForFunction(id=>document.querySelector("#meta").textContent.includes(id) && document.querySelectorAll(".stage").length>=9 && document.querySelectorAll("#logs code").length>0,data.trace.traceId);
  await page.waitForFunction(()=>document.querySelector("#alerts").textContent.includes("恢复")&&document.querySelector("#alerts").textContent.includes("触发"));
  const link=await page.locator("#detail").getAttribute("href");
  assert(link.includes(data.trace.traceId)&&link.includes(data.trace.id));
  await page.screenshot({path:"reports/trace.png",fullPage:true});
  await page.setViewportSize({width:390,height:850});
  assert(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1));
  await page.screenshot({path:"reports/trace-mobile.png",fullPage:true});
  await page.setViewportSize({width:1440,height:1000});
  assert.deepEqual(errors,[]);
  console.log('PASS desktop and phone, live logs and trace');
  await page.goto("http://127.0.0.1:3411/d/swap-overview");
  await page.getByText(/^9[,. ]?873$/).first().waitFor();
  const body=()=>page.locator("body").innerText();
  console.log('grafana', (await body()).slice(0,310));
  await page.screenshot({path:"reports/grafana.png"});
  assert((await body()).includes('在线站点'));
  assert((await body()).includes('待业务回执'));
  await page.goto(link);
  await page.getByText("station.created",{exact:true}).first().waitFor();
  await page.getByText("postgres.commit",{exact:true}).first().waitFor();
  console.log("detail", (await body()).slice(0,510));
  await page.screenshot({path:"reports/grafana-trace.png"});
  assert((await body()).includes('Tempo · 各环节实际耗时'));
  console.log("browser errors",errors.slice(0,2));
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
