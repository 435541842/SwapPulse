// 用项目 CA 验证 HTTPS，记录本次本机证书的公钥，临时浏览器仅信任该公钥。
const fs=require("node:fs"),tls=require("node:tls"),crypto=require("node:crypto");
function pin(port=5412){
  return new Promise((resolve,reject)=>{
    const s=tls.connect({host:"127.0.0.1",port,ca:fs.readFileSync(".run/ca.crt")},()=>{
      const key=s.getPeerX509Certificate().publicKey.export({type:"spki",format:"der"});
      resolve(crypto.createHash("sha256").update(key).digest("base64"));s.destroy();
    });s.on("error",reject);
  });
}
module.exports=pin;
