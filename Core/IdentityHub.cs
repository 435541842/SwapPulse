using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

// 独立本地 OIDC 提供方。授权码存储只用于演示，进程重启后未兑换的授权码自然失效。
// Web 端无权读取员工密码、验证器种子和签名私钥。
public static class IdentityHub
{
    public const string Authority="https://127.0.0.1:5450";
    const string Protocol=OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    const string Dir="/identity/";
    public sealed record Person(string Name,string Role,string Hash,string Seed,string Version);
    public sealed record Input(string Name,string Role,string Password,string Key);
    static readonly PasswordHasher<string> Hasher=new();
    static readonly Lock Gate=new();
    static readonly Dictionary<string,long> Used=[];
    static IDataProtector Protector=null!;
    public static bool Safe(string? name)=>name!=null && Regex.IsMatch(name,@"\A[a-z][a-z0-9_-]{2,39}\z");
    static Person? Get(string name)
    {
        if(!Safe(name)||!File.Exists(Dir+name+".account"))return null;
        return JsonSerializer.Deserialize<Person>(Protector.Unprotect(File.ReadAllText(Dir+name+".account")));
    }
    // 管理只通过本机 Docker 管理通道执行。更新或停用即变更版本，已有跨入口会话随即失效。
    public static void Account()
    {
        Protector=DataProtectionProvider.Create(new DirectoryInfo(Dir+"dp"),b=>b.SetApplicationName("swap-idp")
            .ProtectKeysWithCertificate(X509Certificate2.CreateFromPemFile(Dir+"wrapping.pem"))).CreateProtector("staff.v1");
        var x=JsonSerializer.Deserialize<Input>(Console.ReadLine()!)!;
        if(!Safe(x.Name))throw new InvalidDataException("invalid name");
        string target=Dir+x.Name+".account",version="/directory/"+x.Name;
        if(x.Role=="disabled"){
            File.Delete(version);
            File.Delete(target);
            Console.WriteLine("disabled");return;
        }
        if(x.Password.Length<14 || x.Role is not ("admin" or "operator" or "viewer") ||
            !Regex.IsMatch(x.Key,@"\A[A-Z2-7]{32}\z"))throw new InvalidDataException("invalid credentials");
        string v=Guid.NewGuid().ToString("N");
        var account=new Person(x.Name,x.Role,Hasher.HashPassword(x.Name,x.Password),x.Key,v);
        Store(target,Protector.Protect(JsonSerializer.Serialize(account)));
        Store(version,v);
        Console.WriteLine("enabled");
    }
    static void Store(string path,string value){
        string tmp=path+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp,value);
        if(!OperatingSystem.IsWindows())File.SetUnixFileMode(tmp,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        File.Move(tmp,path,true);
    }
    public static async Task Run()
    {
        var builder=WebApplication.CreateBuilder();
        var tls=X509Certificate2.CreateFromPemFile("/pki/idp.pem");
        builder.WebHost.ConfigureKestrel(k=>k.ListenAnyIP(5450,s=>s.UseHttps(tls)));
        builder.Services.AddDataProtection().SetApplicationName("swap-idp").PersistKeysToFileSystem(new DirectoryInfo(Dir+"dp"))
            .ProtectKeysWithCertificate(X509Certificate2.CreateFromPemFile(Dir+"wrapping.pem"));
        builder.Services.AddIdentityCore<Person>().AddUserStore<TokenStore>();
        builder.Services.AddAntiforgery(o=>{o.Cookie.Name="__Host-SwapIdpXsrf";o.Cookie.SecurePolicy=CookieSecurePolicy.Always;o.Cookie.Path="/";});
        builder.Services.AddRateLimiter(o=>{
            o.RejectionStatusCode=429;
            o.AddFixedWindowLimiter("mfa",a=>{a.PermitLimit=16;a.Window=TimeSpan.FromMinutes(1);a.QueueLimit=0;});
        });
        builder.Services.AddAuthentication().AddCookie("handoff",o=>{
            o.Cookie.Name="__Host-IdpOnce";o.Cookie.Path="/";o.Cookie.SecurePolicy=CookieSecurePolicy.Always;
            o.Cookie.SameSite=SameSiteMode.Strict;o.ExpireTimeSpan=TimeSpan.FromMinutes(1);o.SlidingExpiration=false;
        });
        builder.Services.AddDbContext<Grants>(o=>{o.UseInMemoryDatabase("grants");o.UseOpenIddict();});
        builder.Services.AddOpenIddict().AddCore(o=>o.UseEntityFrameworkCore().UseDbContext<Grants>()).AddServer(o=>{
            o.SetIssuer(new Uri(Authority+"/")).SetAuthorizationEndpointUris("/connect/authorize").SetTokenEndpointUris("/connect/token");
            o.AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange();
            o.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2));
            o.AddSigningCertificate(X509Certificate2.CreateFromPemFile(Dir+"signing.pem")).AddEphemeralEncryptionKey();
            o.RegisterScopes(Scopes.Profile);
            o.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough();
        });
        var app=builder.Build();
        Protector=app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("staff.v1");
        await using(var scope=app.Services.CreateAsyncScope()){
            var manager=scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            await manager.CreateAsync(new OpenIddictApplicationDescriptor{
                ClientId="swap-board", ClientSecret=File.ReadAllText("/oidc/client"),ClientType=ClientTypes.Confidential,
                RedirectUris={new Uri("https://127.0.0.1:5412/signin-oidc"),new Uri("https://127.0.0.1:5413/signin-oidc")},
                Permissions={Permissions.Endpoints.Authorization,Permissions.Endpoints.Token,Permissions.GrantTypes.AuthorizationCode,
                    Permissions.ResponseTypes.Code,Permissions.Scopes.Profile}
            });
        }
        app.Use(async(c,next)=>{
            c.Response.Headers.CacheControl="no-store";c.Response.Headers["Referrer-Policy"]="no-referrer";
            c.Response.Headers["X-Frame-Options"]="DENY";
            if(c.Request.Host.Value!="127.0.0.1:5450"){c.Response.StatusCode=400;return;}
            await next(c);
        });
        app.UseAuthentication();app.UseRateLimiter();
        app.MapGet("/connect/authorize",(HttpContext c,IAntiforgery xsrf)=>{
            var token=System.Net.WebUtility.HtmlEncode(xsrf.GetAndStoreTokens(c).RequestToken);
            var query=System.Net.WebUtility.HtmlEncode(c.Request.QueryString.Value);
            return Results.Content($$"""
              <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
              <title>SwapPulse · 员工验证</title><style>body{font:15px system-ui;margin:0;background:#071421;color:#e4f0fc}
              form{max-width:370px;margin:10vh auto;padding:32px;border:1px solid #24455d;background:#102539;border-radius:18px}
              input,button{font:inherit;display:block;width:100%;box-sizing:border-box;padding:13px;border:1px solid #355568;border-radius:8px;margin:6px 0 20px;background:#091a29;color:white}
              button,small{color:#5ce7c9}button{background:#5ce7c9;color:#10302f;font-weight:700;cursor:pointer}p{color:#9db4ca}</style>
              <form method="post" action="/verify"><small>SWAPPULSE　/　V14.0</small><h1>员工身份验证</h1>
              <p>使用个人账号和验证器中的六位动态码登录。</p>
              <input type="hidden" name="__RequestVerificationToken" value="{{token}}"><input type="hidden" name="query" value="{{query}}">
              <label>账号<input name="name" autocomplete="username" required></label>
              <label>密码<input type="password" name="password" autocomplete="current-password" required></label>
              <label>动态验证码<input name="code" pattern="[0-9]{6}" inputmode="numeric" autocomplete="one-time-code" required></label>
              <button>验证并登录</button></form></html>
              ""","text/html; charset=utf-8");
        }).AddEndpointFilter(async (context,next)=>{
            var c=context.HttpContext;
            var pending=await c.AuthenticateAsync("handoff");
            if(!pending.Succeeded)return await next(context);
            await c.SignOutAsync("handoff");
            var user=Get(pending.Principal!.FindFirstValue("account")!);
            if(user==null||user.Version!=pending.Principal.FindFirstValue("version") ||
                pending.Principal.FindFirstValue("query")!=c.Request.QueryString.Value)return Results.Unauthorized();
            var identity=new ClaimsIdentity("oidc",Claims.Name,Claims.Role);
            identity.SetClaim(Claims.Subject,user.Name).SetClaim("staff_role",user.Role).SetClaim("staff_version",user.Version)
                .SetClaim("amr","mfa");
            identity.SetDestinations(_=>[Destinations.IdentityToken]);
            var principal=new ClaimsPrincipal(identity);
            principal.SetScopes(c.GetOpenIddictServerRequest()!.GetScopes());
            return Results.SignIn(principal,authenticationScheme:Protocol);
        });
        app.MapPost("/verify",async (HttpContext c,IAntiforgery xsrf,UserManager<Person> manager)=>{
            if(!await xsrf.IsRequestValidAsync(c))return Results.BadRequest();
            var f=await c.Request.ReadFormAsync();
            var user=Get(f["name"].ToString());
            var code=f["code"].ToString();var query=f["query"].ToString();
            if(user==null||!query.StartsWith('?')||query.Length>6000||!Regex.IsMatch(code,@"\A[0-9]{6}\z")||
                Hasher.VerifyHashedPassword(user.Name,user.Hash,f["password"].ToString())==PasswordVerificationResult.Failed||
                !await new AuthenticatorTokenProvider<Person>().ValidateAsync("login",code,manager,user))
                return Results.Text("账号、密码或验证码有误，请返回重试。",statusCode:401);
            lock(Gate){
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach(var k in Used.Where(kv=>kv.Value<now).Select(kv=>kv.Key).ToArray())Used.Remove(k);
                if(!Used.TryAdd(user.Name+"-"+code,now+180))return Results.Text("验证码已使用，请等待下一次刷新。",statusCode:401);
            }
            await c.SignInAsync("handoff",new ClaimsPrincipal(new ClaimsIdentity([
              new Claim("account",user.Name),new Claim("version",user.Version),new Claim("query",query)],"handoff")));
            return Results.LocalRedirect("/connect/authorize"+query);
        }).RequireRateLimiting("mfa");
        app.MapPost("/connect/token",async (HttpContext c)=>{
            var ticket=await c.AuthenticateAsync(Protocol);
            if(ticket.Principal?.FindFirstValue(Claims.Subject) is not string name ||
                Get(name)?.Version!=ticket.Principal.FindFirstValue("staff_version"))
                return Results.Forbid(authenticationSchemes:[Protocol]);
            return Results.SignIn(ticket.Principal,authenticationScheme:Protocol);
        });
        await app.RunAsync();
    }
    sealed class Grants(DbContextOptions<Grants> options):DbContext(options);
    // 只使用 ASP.NET Identity 的验证器校验，人员创建/停用由本机管理通道负责。
    sealed class TokenStore:IUserAuthenticatorKeyStore<Person>
    {
        public Task<string?> GetAuthenticatorKeyAsync(Person u,CancellationToken ct)=>Task.FromResult<string?>(u.Seed);
        public Task<string> GetUserIdAsync(Person u,CancellationToken ct)=>Task.FromResult(u.Name);
        public Task<string?> GetUserNameAsync(Person u,CancellationToken ct)=>Task.FromResult<string?>(u.Name);
        public Task<string?> GetNormalizedUserNameAsync(Person u,CancellationToken ct)=>GetUserNameAsync(u,ct);
        public Task<Person?> FindByIdAsync(string n,CancellationToken ct)=>Task.FromResult(Get(n));
        public Task<Person?> FindByNameAsync(string n,CancellationToken ct)=>Task.FromResult(Get(n));
        public Task SetAuthenticatorKeyAsync(Person u,string k,CancellationToken ct)=>throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(Person u,string? n,CancellationToken ct)=>throw new NotSupportedException();
        public Task SetUserNameAsync(Person u,string? n,CancellationToken ct)=>throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(Person u,CancellationToken ct)=>throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(Person u,CancellationToken ct)=>throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(Person u,CancellationToken ct)=>throw new NotSupportedException();
        public void Dispose(){}
    }
}
