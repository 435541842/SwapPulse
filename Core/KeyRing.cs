using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MQTTnet;
using MQTTnet.Client;

public static class KeyRing
{
    public static void Initialize(X509Certificate2 root)
    {
        // 每个角色独立的密钥。签名私钥不挂载到大屏容器，根私钥仅离线签发工具可见。
        foreach(var dir in new[]{"/identity/","/oidc/"}){
            foreach(string name in dir=="/identity/"?new[]{"wrapping","signing"}:new[]{"wrapping"}){
                string path=dir+name+".pem";
                if(File.Exists(path))continue;
                using var rsa=RSA.Create(3072);
                var req=new CertificateRequest("CN=Swap14-"+name,rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509KeyUsageExtension(name=="signing"?X509KeyUsageFlags.DigitalSignature:X509KeyUsageFlags.KeyEncipherment,true));
                using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10),DateTimeOffset.UtcNow.AddYears(3));
                Save(path,cert.ExportCertificatePem()+"\n"+rsa.ExportPkcs8PrivateKeyPem());
            }
        }
        Save("/oidc/ca.crt",root.ExportCertificatePem());
        if(!File.Exists("/oidc/client"))Save("/oidc/client",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    }
    public static void Save(string path,string text)
    {
        string tmp=path+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp,text);
        if(!OperatingSystem.IsWindows())File.SetUnixFileMode(tmp,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        File.Move(tmp,path,true);
    }
    public static void Publish(X509Certificate2 root)
    {
        var builder=new CertificateRevocationListBuilder();
        var dir=Directory.CreateDirectory("/keys/ca/revoked");
        foreach(var path in dir.EnumerateFiles("*.crt")){
            using var old=X509Certificate2.CreateFromPem(File.ReadAllText(path.FullName));
            if(old.NotAfter.ToUniversalTime()>DateTime.UtcNow)builder.AddEntry(old,new DateTimeOffset(path.CreationTimeUtc),X509RevocationReason.Superseded);
        }
        var now=DateTimeOffset.UtcNow;
        var bytes=builder.Build(root,now.ToUnixTimeMilliseconds(),now.AddDays(30),HashAlgorithmName.SHA256,null,now.AddMinutes(-1));
        Save("/crl/stations.crl",PemEncoding.WriteString("X509 CRL",bytes));
    }
    public static void Serve()
    {
        var app=WebApplication.CreateBuilder().Build();
        app.MapGet("/stations.crl",()=>Results.File("/crl/stations.crl","application/pkix-crl"));
        app.Run();
    }
    public static bool Service(string? value)
    {
        if(string.IsNullOrEmpty(value)||value.Length>160)return false;
        try{
            var digest=SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return File.ReadLines("/automation/digests").Any(line=>CryptographicOperations.FixedTimeEquals(digest,Convert.FromHexString(line)));
        }catch(IOException){return false;}
    }
    public static void UpdateService()
    {
        var values=Console.In.ReadToEnd().Split('\n',StringSplitOptions.RemoveEmptyEntries);
        if(values.Length is <1 or >2||values.Any(s=>s.Length!=64||!s.All(char.IsAsciiHexDigit)))throw new ArgumentException();
        Save("/automation/digests",string.Join("\n",values));
    }
    // 仅供验收命令使用，在内存中持有旧证书，绝不写入日志。
    public static async Task CheckRevocation()
    {
        string previous=await Console.In.ReadToEndAsync();
        using var old=X509Certificate2.CreateFromPem(previous,previous);
        foreach(var site in new[]{1,2,3}){
            using var good=Wire.Factory.CreateMqttClient();
            string host="edge"+site;
            await Wire.Dial(good,Certificates.Secure("valid-"+site,host,1883,"1"),default);
            using var stale=Wire.Factory.CreateMqttClient();
            var opt=new MqttClientOptionsBuilder().WithClientId("superseded-"+site).WithTcpServer(host,1883)
              .WithTlsOptions(t=>t.UseTls().WithTargetHost(host).WithClientCertificates([old])
                .WithTrustChain(new X509Certificate2Collection(X509Certificate2.CreateFromPem(File.ReadAllText("/pki/ca.crt"))))).Build();
            bool denied=false;
            try{await Wire.Dial(stale,opt,default);}
            catch(Exception ex)when(ex is not OperationCanceledException){denied=true;}
            Console.WriteLine($"site {site} valid accepted, previous denied={denied}");
            if(!denied)Environment.ExitCode=2;
        }
    }
}
