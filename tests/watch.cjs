// 保持浏览器标签页不动，检查当前 WebSocket 所在整个机房掉线后，是否自动连到其他协调器。
const {chromium}=require("playwright-core");
const fs=require("node:fs"), assert=require("node:assert/strict");
(async()=>{
  const target=Number(process.argv[2]), name="board"+target;
  const base=".run/watch-"+target;
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||"/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",headless:true});
  try {
    const page=await browser.newPage({viewport:{width:1440,height:950}});
    page.setDefaultTimeout(150000);
    const errors=[];
    page.on("pageerror",e=>errors.push(e.message));
    // 独立建立多个客户端，选中确实连在待停机房上的一个来观察。
    for(let i=0;i<15;i++){
      await page.goto("http://127.0.0.1:5410/");
      await page.waitForFunction(()=>document.body.dataset.board);
      const current=await page.getAttribute("body","data-board");
      console.log("browser live",current);
      if(current===name) break;
      // 固定数量的静态请求能让轮询入口每次都落到同一实例。穿插一次或两次真实存活探测。
      await page.request.get("http://127.0.0.1:5410/alive");
      if(i>=6)await page.request.get("http://127.0.0.1:5410/alive");
    }
    assert.equal(await page.getAttribute("body","data-board"),name);
    let navigations=0;
    page.on("framenavigated",()=>navigations++);
    await page.click("#haOpen");
    await page.waitForFunction(()=>document.querySelectorAll("#servers>div.good").length===3);
    fs.writeFileSync(base+".ready",name);
    await page.waitForFunction(n=>document.body.dataset.board!==n && document.querySelector("#edgeBoard").textContent===document.body.dataset.board
      && document.querySelector("#haNumber").textContent==="14 / 21" && document.querySelectorAll("#servers>.partial").length===1 && document.querySelector("#edgeOnline").textContent==="9,873" && document.querySelector("#servers>.partial .distribution strong").textContent==="0" && document.querySelector("#servers>.partial .distribution small").textContent==="备用 0 / 4 条",name);
    const to=await page.getAttribute("body","data-board");
    assert(["board1","board2","board3"].includes(to) && to!==name);
    assert.equal(navigations,0);
    assert.deepEqual(errors,[]);
    await page.screenshot({path:"reports/failover-"+target+".png"});
    fs.writeFileSync(base+".json",JSON.stringify({from:name,to,navigations,errors}));
  }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
