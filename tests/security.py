"""V14 在两个 TLS 入口、三个大屏副本上核对会话、权限、审计和站点控制。"""
from http.cookiejar import CookieJar
import ssl,json,urllib.request as http,urllib.error,datetime
from pathlib import Path
def secret(name):
    return dict(line.split("=",1) for line in Path('.env').read_text().splitlines() if "=" in line)[name]
def transport():
    return http.build_opener(http.ProxyHandler({}),http.HTTPSHandler(context=ssl.create_default_context(cafile=".run/ca.crt")),http.HTTPCookieProcessor(CookieJar()))
def call(client,path,data=None,port=5412,intent=True,custom=None):
    url=("https" if port in (5412,5413) else "http")+f"://127.0.0.1:{port}/api/"+path
    headers={"Content-Type":"application/json"}
    if intent:headers["X-Swap-Intent"]="control"
    if custom:headers.update(custom)
    req=http.Request(url,None if data is None else json.dumps(data).encode(),headers)
    try:
        with client.open(req,timeout=15) as response:
            body=response.read()
            return response.status,json.loads(body) if body else None
    except urllib.error.HTTPError as e:return e.code,None
def login(user="admin"):
    c=transport()
    from users import create,authenticate
    return authenticate(c,create(user))
def run():
    c=transport()
    assert call(c,"ops/login",{"user":"admin","key":"bad"})[0] in (401,404)
    assert call(c,"ops/me")[0]==401
    assert call(c,"simulation",{"action":"speed","speed":1},5410)[0]==403
    assert call(c,"ops/audit",port=5410)[0]==403
    from users import create,authenticate,apply
    person=create("viewer")
    authenticate(transport(),person,True)
    v=authenticate(transport(),person)
    assert call(v,"simulation",{"action":"speed","speed":1})[0]==403
    assert call(v,"ops/audit")[0]==403
    assert call(login("operator"),"ops/devices/1/disable",{})[0]==403
    apply(person[0],"disabled")
    assert call(v,"ops/me",port=5413)[0]==401
    a=login()
    boards=set()
    for i in range(18):
        status,d=call(a,"ops/me",port=5412+i%2)
        assert status==200 and d['user']=="admin"
        boards.add(d["board"])
    assert len(boards)==3,boards
    assert call(a,"ops/devices/1/disable",{},intent=False)[0]==403
    assert call(a,"ops/devices/1/disable",{},custom={"Origin":"https://invalid.example"})[0]==403
    assert call(a,"ops/devices/1")[1]["enabled"]
    try:
        assert call(a,"ops/devices/1/disable",{})[0]==200
        assert not call(a,"ops/devices/1",port=5413)[1]["enabled"]
    finally:assert call(a,"ops/devices/1/enable",{})[0]==200
    rows=call(a,"ops/audit")[1]
    assert any(r["status"]==403 for r in rows) and any(r["action"].endswith("/disable") and r["status"]==200 for r in rows)
    assert call(a,"ops/logout",{})[0]==204 and call(a,"ops/me",port=5413)[0]==401
    report=dict(at=datetime.datetime.now(datetime.timezone.utc).isoformat(),pkce=True,mfa=True,disabledSessionDenied=True,shared=sorted(boards),roles=["admin","operator","viewer"],tlsPorts=[5412,5413],denials=["anonymous","http-control","viewer-write","operator-admin","missing-header","cross-origin"],logout=True,deviceDisable=True,audited=True,passed=True)
    Path('reports/security.json').write_text(json.dumps(report,indent=2))
    print("PASS",report)
if __name__=="__main__":run()
