const fs=require("node:fs");
module.exports=async function(page){
  const [name,password,code]=JSON.parse(fs.readFileSync(0,"utf8"));
  await page.click("#login a");
  await page.waitForURL("https://127.0.0.1:5450/connect/authorize?**");
  await page.fill('[name=name]',name);
  await page.fill('[name=password]',password);
  await page.fill('[name=code]',code);
  await page.click("form button");
  await page.waitForSelector("#out");
};
