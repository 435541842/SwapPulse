// 直接加载项目页面，使用真实目录和本地测试帧，无需运行任何 V14 服务。
const {chromium}=require('playwright-core'),fs=require('node:fs'),assert=require('node:assert/strict');
const groups=[2500,2500,2500,2373];
const history=[9873,10000].map(expected=>({
  expected,run:'00000000-1111-2222-3333-'+String(expected).padStart(12,'0'),
  started:Date.now(),rows:expected,gateways:[4936,expected-4936],workers:4,
  partitions:[Math.floor(expected/2),Math.ceil(expected/2)]
}));
const trend={current:Array(60).fill(0),previous:Array(60).fill(0),step:1,end:Date.now()/1000};
const preview=process.argv.includes('--preview');
const empty={
  board:'board1',totalStations:9873,offline:0,busy:0,meanSeconds:0,total:0,today:0,lastMinute:0,
  ignored:0,pending:0,replays:0,speed:0,now:trend.end,regions:[],cities:[],recent:[],
  cache:true,live:trend,hour:trend,day:trend,fleet:{connected:9873,pending:0},pipe:{ready:true,workers:4,queued:0},
  topology:{canStart:true,cooldown:0,expectedWorkers:4,readyGateways:2,
    gateways:[0,1].map(()=>({ready:true,lanes:20,pausedSeconds:0})),
    partitions:[0,1].map(index=>({index,workers:2,queued:0})),
    fleets:groups.map((connected,index)=>({index,first:index*2500+1,last:index*2500+connected,connected,reachable:true,pending:0}))}
};
const sample=preview ? require('./preview.cjs')(empty) : empty;
(async()=>{
 const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME_PATH||'/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'});
 try{
  const p=await browser.newPage({viewport:{width:1440,height:900}});
  const errors=[];p.on('pageerror',err=>errors.push(err.message));p.setDefaultTimeout(8000);
  await p.route('**/*',route=>{
    const url=new URL(route.request().url()),name=url.pathname.slice(1)||'index.html';
    if(url.origin!=='http://127.0.0.1:5410')return route.abort();
    if(name==='china.json'&&!fs.existsSync('wwwroot/china.json'))return route.fulfill({status:204});
    if(name==='api/stations')return route.fulfill({path:'.run/layout-9873.json'});
    if(name==='api/ha')return route.fulfill({json:{
      sampled:sample.now,ready:true,hosts:[],groups:[{name:'Board',nodes:[1,2,3].map(i=>({name:'board'+i,up:true}))}]
    }});
    if(name==='api/history')return route.fulfill({json:history});
    if(name==='api/overview')return route.fulfill({json:sample});
    if(name==='signalr.min.js')return route.fulfill({contentType:'application/javascript',body:
      'window.signalR={HttpTransportType:{},HubConnectionBuilder:class {withUrl(){return this} withAutomaticReconnect(){return this} build(){return this} on(name,handler){if(name==="frame")this.frame=handler} onclose(){} onreconnecting(){} start(){this.frame('+JSON.stringify(sample)+')}}}'});
    if(name.startsWith('api/'))return route.fulfill({json:[]});
    if(!/^[a-z0-9.\-]+$/.test(name)||!fs.existsSync('wwwroot/'+name))return route.abort();
    return route.fulfill({path:'wwwroot/'+name});
  });
  await p.goto('http://127.0.0.1:5410/');
  const value=id=>p.locator('#'+id).textContent();
  assert.equal(await value('allStations'),'9,873');
  if(preview){
    assert(!fs.existsSync("wwwroot/china.json"), "Preview requires the built-in grouped view");
    await p.waitForSelector('#ranks button');
    await p.waitForSelector('#haOpen.good');
    await p.screenshot({path:'.run/dashboard.png',animations:'disabled'});
    await p.locator('#layers button').last().click();
    await p.screenshot({path:'.run/heat.png',animations:'disabled'});
  }
  if(!fs.existsSync("wwwroot/china.json")){
    assert.match(await p.locator(".region h2").textContent(), /示意图/);
    await p.locator("#layers button").last().click();
    await p.locator("#layers button").first().click();
    await p.click("#in");
    await p.click("#reset");
    const middle = await p.locator("#map").boundingBox();
    await p.mouse.click(middle.x+middle.width/2,middle.y+middle.height*0.57);
    await p.waitForSelector("#info:not([hidden])");
    await p.click("#closeInfo");
  }
  await p.click('#control');
  assert.equal(await value('sOnline'),'9,873 / 9,873');
  assert.equal(await value('burst'),'发送 9,873 笔');
  assert((await value('fleetNodes')).includes('7501–9873'));
  await p.click('#closeModal');
  await p.click('#history');
  await p.waitForSelector('#records details');
  assert.deepEqual(await p.locator('#records summary b').allTextContents(),['9,873 / 9,873','10,000 / 10,000']);
  assert((await value('summary')).includes('2 批完整'));
  await p.goto('http://127.0.0.1:5410/ops.html');
  await p.waitForSelector('progress');
  assert.equal(await value('online'),'9,873');
  assert.equal(await p.locator('progress').last().getAttribute('max'),'2373');
  assert.deepEqual(errors,[]);
  console.log('PASS dashboard, controls, history and operations');
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
