from pathlib import Path
import sys,atexit,time,base64,hmac,struct,secrets,re,html,urllib.parse,urllib.error
sys.path.insert(0,str(Path("ops").resolve()))
from staff import apply,newkey
def create(role):
    name="qa"+secrets.token_hex(5)
    pw=secrets.token_urlsafe(26)
    key=newkey()
    apply(name,role,pw,key)
    atexit.register(apply,name,"disabled")
    return name,pw,key
def otp(key):
    msg=struct.pack(">Q",int(time.time())//30)
    digest=hmac.digest(base64.b32decode(key),msg,"sha1")
    i=digest[-1]&15
    return "%06d"%((int.from_bytes(digest[i:i+4],"big")&0x7fffffff)%1000000)
def authenticate(c,account,invalid=False,code=None):
    name,pw,key=account
    with c.open("https://127.0.0.1:5412/sso",timeout=14) as response:
        assert response.url.startswith("https://127.0.0.1:5450/connect/authorize?")
        page=response.read().decode()
    inputs={k:html.unescape(v) for k,v in re.findall(r'<input type="hidden" name="([^"]+)" value="([^"]*)"',page)}
    assert "code_challenge_method=S256" in inputs["query"]
    data=dict(inputs,name=name,password=pw,code=code if code is not None else ("invalid" if invalid else otp(key)))
    try:
        with c.open("https://127.0.0.1:5450/verify",urllib.parse.urlencode(data).encode(),timeout=20) as response:
            assert response.url=="https://127.0.0.1:5412/ops.html" and not invalid
    except urllib.error.HTTPError as e:
        if not invalid or e.code!=401:raise RuntimeError("OIDC HTTP "+str(e.code)+" at "+urllib.parse.urlsplit(e.url).path) from None
        return
    return c
