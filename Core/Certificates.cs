using MQTTnet;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MQTTnet.Client;

// 仅由无网络的一次性初始化容器签发。业务进程看不到根私钥和其他站组的私钥。
public static class Certificates
{
    static readonly string[] Groups=["fleet0","fleet1","fleet2","fleet3","ingress","worker","broker","web","idp"];
    public static void Provision(int rotate=0)
    {
        string root="/keys/ca";
        Directory.CreateDirectory(root);
        using var ec=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if(!File.Exists(root+"/root.pem"))
        {
            if(Groups.Any(g=>File.Exists("/keys/"+g+"/ca.crt")))throw new Exception("签发卷缺失，拒绝覆盖旧证书");
            var req=new CertificateRequest("CN=SwapPulse V14 Local CA",ec,HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
            using var c=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-2),DateTimeOffset.UtcNow.AddYears(5));
            Save(root+"/root.pem",c.ExportCertificatePem()+"\n"+ec.ExportPkcs8PrivateKeyPem(),true);
        }
        using var ca=X509Certificate2.CreateFromPemFile(root+"/root.pem");
        KeyRing.Initialize(ca);
        foreach(string group in Groups)
        {
            var dir="/keys/"+group+"/";
            Directory.CreateDirectory(dir);
            if(File.Exists(dir+"ca.crt") && File.ReadAllText(dir+"ca.crt")!=ca.ExportCertificatePem())
                throw new Exception("检测到不一致的签发卷");
            Save(dir+"ca.crt",ca.ExportCertificatePem());
        }
        void Issue(string group,string name,bool server=false)
        {
            var path="/keys/"+group+"/"+name;
            if(File.Exists(path+".pem") && (!server || File.Exists(path+".crt"))){
                using var old=X509Certificate2.CreateFromPem(File.ReadAllText(path+".pem"));
                if(old.NotAfter.ToUniversalTime()>DateTime.UtcNow.AddDays(30) &&
                    (server||old.Extensions["2.5.29.31"]!=null) && (rotate==0||name!=rotate.ToString()))return;
                if(!server && old.Extensions["2.5.29.31"]!=null){
                    Directory.CreateDirectory(root+"/revoked");
                    Save(root+"/revoked/"+old.SerialNumber+".crt",old.ExportCertificatePem());
                }
            }
            using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req=new CertificateRequest("CN="+name,key,HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new Oid(server?"1.3.6.1.5.5.7.3.1":"1.3.6.1.5.5.7.3.2")},false));
            if(!server)req.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension(["http://crl:8080/stations.crl"]));
            if(server)
            {
                var san=new SubjectAlternativeNameBuilder();
                if(group is "web" or "idp"){san.AddDnsName("localhost");san.AddIpAddress(IPAddress.Loopback);}
                else for(int i=1;i<=3;i++){san.AddDnsName("edge"+i);san.AddDnsName("broker"+i);}
                req.CertificateExtensions.Add(san.Build());
            }
            using var cert=req.Create(ca,DateTimeOffset.UtcNow.AddHours(-1),DateTimeOffset.UtcNow.AddYears(1),RandomNumberGenerator.GetBytes(16));
            var pub=cert.ExportCertificatePem();
            if(server) Save(path+".crt",pub);
            Save(path+".pem",pub+"\n"+key.ExportPkcs8PrivateKeyPem()+"\n",!server);
        }
        Issue("web","localhost",true);
        Issue("idp","idp",true);
        Issue("broker","mqtt",true);
        Issue("ingress","ingress");
        Issue("worker","worker");
        for(int i=0;i<Wire.FleetCount;i++)
        {
            Issue("fleet"+i,"relay"+i);
            foreach(int n in Wire.Stations(i))Issue("fleet"+i,n.ToString());
            Console.WriteLine($"已核对第 {i+1} 组证书");
        }
        KeyRing.Publish(ca);
    }

    static void Save(string file,string text,bool secret=false)
    {
        File.WriteAllText(file+".tmp",text);
        if(!OperatingSystem.IsWindows() && secret)File.SetUnixFileMode(file+".tmp",UnixFileMode.UserRead|UnixFileMode.UserWrite);
        File.Move(file+".tmp",file,true);
    }

    static readonly Lazy<X509Certificate2> Ca=new(()=>X509Certificate2.CreateFromPem(File.ReadAllText("/pki/ca.crt")));
    public static MqttClientOptions Secure(string id,string host,int port, string name)
    {
        // 每个连接各用自己的证书，按 DNS 名及专用根验证服务端。
        var cert=X509Certificate2.CreateFromPemFile("/pki/"+name+".pem");
        return new MqttClientOptionsBuilder().WithClientId(id).WithTcpServer(host,port)
            .WithCleanSession().WithKeepAlivePeriod(TimeSpan.FromSeconds(35)).WithTimeout(TimeSpan.FromSeconds(15))
            .WithTlsOptions(t=>t.UseTls().WithTargetHost(host).WithClientCertificates([cert])
                .WithTrustChain(new X509Certificate2Collection(Ca.Value))).Build();
    }

    // 从站端网络用真实握手验证 mTLS、自己的订阅和跨站主题隔离。
    public static async Task Test()
    {
        for(int site=1;site<=3;site++)
        {
            using var c=Wire.Factory.CreateMqttClient();
            await Wire.Dial(c,Secure("verification-"+site,"edge"+site,1883,"1"),default);
            await Wire.Subscribe(c,"swap/1/ack",default);
            Console.WriteLine($"PASS site {site}: own topic");
            bool refused=false;
            try {await Wire.Subscribe(c,"swap/2/ack",default);}catch(Exception){refused=true;}
            if(!refused)throw new Exception("cross-station subscription accepted");
            using var publish=Wire.Factory.CreateMqttClient();
            await Wire.Dial(publish,Secure("verification-pub-"+site,"edge"+site,1883,"1"),default);
            refused=false;
            try {
                var result=await publish.PublishAsync(Wire.Message(Wire.Topic(2),new byte[]{0}));
                refused=!result.IsSuccess;
            }catch(Exception){refused=true;}
            if(!refused)throw new Exception("cross-station publish accepted");
            using var anonymous=Wire.Factory.CreateMqttClient();
            bool rejected=false;
            try
            {
                await Wire.Dial(anonymous,new MqttClientOptionsBuilder().WithClientId("unregistered")
                    .WithTcpServer("edge"+site,1883).WithTlsOptions(t=>t.UseTls().WithTrustChain(new X509Certificate2Collection(Ca.Value))).Build(),default);
            }catch(Exception){rejected=true;}
            if(!rejected)throw new Exception("client certificate missing");
            Console.WriteLine($"PASS site {site}: wrong topic and missing certificate denied");
        }
    }
}
