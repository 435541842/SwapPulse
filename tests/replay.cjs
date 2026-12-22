// 只打开本地离线回放，检查切换、采样点和小屏布局。
const {chromium}=require('playwright-core');
const path=require('node:path'),{pathToFileURL}=require('node:url'),assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME_PATH||"/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"});
 try{
   const page=await browser.newPage({viewport:{width:1320,height:900}});
   const errors=[];
   page.on('pageerror',x=>errors.push(x.message));
   await page.goto(pathToFileURL(path.resolve('reports/机房演练回放.html')).href);
   for(const i of [2,1,0]){
     const d=require('../reports/site-'+(i+1)+'.json');
     await page.locator('nav button').nth(i).click();
     assert.equal(await page.locator('#connected').innerText(),'9,873');
     assert.equal(await page.locator('#pending').innerText(),'0');
     assert.equal(await page.locator('#lan article.off b').innerText(),'0');
     assert.equal(await page.locator('#daily').innerText(),d.daily.toLocaleString('zh-CN'));
     await page.locator('#range').press('Home');
     assert.equal(await page.locator('#stamp').innerText(),'+0.00 s');
     assert.equal(await page.locator('#lan article.off').count(),0);
     await page.click('#play');
     await page.waitForSelector('#lan .off');
     await page.click('#play');
     assert.equal(await page.locator('#play').innerText(),'播放');
     await page.locator('#range').press('End');
   }
   await page.locator("h1").click();
   await page.screenshot({path:'reports/replay.png',fullPage:true});
   await page.setViewportSize({width:390,height:850});
   assert(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1));
   assert.deepEqual(errors,[]);
   console.log("PASS offline replay, all sites, keyboard, phone layout");
 }finally{await browser.close()}
})().catch(err=>{console.error(err);process.exitCode=1});
