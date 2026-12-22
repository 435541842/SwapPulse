using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;

// 本机身份服务和外部企业 IdP 都走授权码 + PKCE。外部 IdP 必须提供 MFA 证明及三种授权角色之一。
public static class Federation
{
    static readonly string Issuer=Environment.GetEnvironmentVariable("SWAP_ISSUER")??IdentityHub.Authority;
    public static bool Local=>Issuer==IdentityHub.Authority;
    public static void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddDataProtection().SetApplicationName("swap-board-v14")
            .PersistKeysToFileSystem(new DirectoryInfo("/oidc/dp"))
            .ProtectKeysWithCertificate(X509Certificate2.CreateFromPemFile("/oidc/wrapping.pem"));
        builder.Services.AddAuthentication().AddCookie("unused").AddOpenIdConnect("sso",o=>{
            o.Authority=Issuer;
            o.ClientId=Local?"swap-board":Wire.Secret("SWAP_CLIENT_ID");
            o.ClientSecret=Local?File.ReadAllText("/oidc/client"):Wire.Secret("SWAP_CLIENT_SECRET");
            o.RequireHttpsMetadata=true;o.UsePkce=true;o.MapInboundClaims=false;o.SaveTokens=false;
            o.SignInScheme="unused";o.CallbackPath="/signin-oidc";
            o.ResponseType=OpenIdConnectResponseType.Code;o.ResponseMode=OpenIdConnectResponseMode.Query;
            o.Scope.Clear();o.Scope.Add("openid");o.Scope.Add("profile");
            o.TokenValidationParameters.ValidAudience=o.ClientId;
            if(Local)
            {
                // 仅替换本机回环地址的 TCP 路由，仍按签发者的 HTTPS 主机名和专用 CA 校验证书。
                var handler=new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false};
                handler.ConnectCallback=async (ctx,ct)=>{
                    if(ctx.DnsEndPoint.Host!="127.0.0.1"||ctx.DnsEndPoint.Port!=5450)throw new InvalidOperationException();
                    var client=new Socket(SocketType.Stream,ProtocolType.Tcp);
                    try{await client.ConnectAsync("idp",5450,ct);return new NetworkStream(client,true);}
                    catch{client.Dispose();throw;}
                };
                handler.SslOptions.CertificateChainPolicy=new X509ChainPolicy{
                    TrustMode=X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore={X509Certificate2.CreateFromPem(File.ReadAllText("/oidc/ca.crt"))},
                    RevocationMode=X509RevocationMode.NoCheck
                };
                o.BackchannelHttpHandler=handler;
            }
            o.Events.OnTicketReceived=async ctx=>{
                var p=ctx.Principal!;
                string? person=p.FindFirst("sub")?.Value,version=p.FindFirst("staff_version")?.Value;
                var roles=p.FindAll("staff_role").Select(c=>c.Value).Distinct().ToArray();
                ctx.HandleResponse();
                if(person==null||person.Length>128||roles.Length!=1||roles[0] is not ("admin" or "operator" or "viewer")||
                   !p.HasClaim("amr","mfa")||(Local&&!Current(person,version)))
                {ctx.Response.StatusCode=403;return;}
                var db=ctx.HttpContext.RequestServices.GetRequiredService<NpgsqlDataSource>();
                await Access.Issue(ctx.HttpContext,db,roles[0],person,Local?version:null,Issuer);
                ctx.Response.Redirect("/ops.html");
            };
            o.Events.OnRemoteFailure=ctx=>{ctx.HandleResponse();ctx.Response.StatusCode=401;return ctx.Response.WriteAsync("认证失败，请返回运维中心重新登录。");};
        });
    }
    public static bool Current(string name,string? version)
    {
        if(!IdentityHub.Safe(name)||string.IsNullOrEmpty(version))return false;
        try{return File.ReadAllText("/directory/"+name)==version;}
        catch(IOException){return false;}
    }
    public static bool Valid(string issuer,string person,string? version)=>issuer==Issuer&&(!Local||Current(person,version));
    public static void Map(WebApplication app)
    {
        app.Use(async(c,next)=>{
            if(c.Request.Path is var path && (path.StartsWithSegments("/signin-oidc")||path.StartsWithSegments("/sso"))){
                if(c.Request.Headers["X-Forwarded-Proto"]!="https"||c.Request.Host.Value is not ("127.0.0.1:5412" or "127.0.0.1:5413"))
                {c.Response.StatusCode=403;return;}
                c.Request.Scheme="https";
            }
            await next(c);
        });
        app.UseAuthentication();
        app.MapGet("/sso",()=>Results.Challenge(new AuthenticationProperties{RedirectUri="/ops.html"},["sso"]));
    }
}
