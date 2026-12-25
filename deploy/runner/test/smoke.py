import base64
import secrets
import http.server
import json
import os
import subprocess
import threading
import time

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec

import tempfile

token = secrets.token_hex(32)
lab = tempfile.mkdtemp()
os.chdir(lab)
key = ec.generate_private_key(ec.SECP256R1())
open("public", "wb").write(
    key.public_key().public_bytes(
        serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo
    )
)
open("token", "w").write(token)
os.makedirs("src/playbooks")
open("src/playbooks/lab.yml", "w").write(
    "- hosts: localhost\n  gather_facts: false\n  tasks:\n    - ansible.builtin.pause: seconds=5\n    - ansible.builtin.debug: msg=runner-ok\n"
)
open("src/ansible.cfg", "w").write("[defaults]\ninventory=hosts\n")
open("src/hosts", "w").write("[lab]\nlocalhost ansible_connection=local\n")
subprocess.run(
    "cd src && git init -q -b main && git add . && git -c user.email=test@example.org -c user.name=test commit -qm test",
    shell=True,
    check=True,
)
cfg = dict(
    Endpoint="http://127.0.0.1:8137/api/runner/",
    TokenFile=lab + "/token",
    PublicKeyFile=lab + "/public",
    Journal=lab + "/jobs",
    GitRepository=dict(Path=lab + "/checkout", Url=lab + "/src", Branch="main"),
    WorkingDirectory=lab + "/checkout",
    AllowedPlaybooks=["playbooks/lab.yml"],
    AllowedLimits=[""],
    Audience="lab",
    Issuer="issuer",
    Subject="operator",
)
passkey = ec.generate_private_key(ec.SECP256R1())
cfg["Approval"] = dict(
    RelyingPartyId="localhost",
    Origin="http://localhost:8137",
    Credentials=[
        dict(
            Id="cGFzc2tleQ",
            PublicKey=base64.b64encode(
                passkey.public_key().public_bytes(
                    serialization.Encoding.DER,
                    serialization.PublicFormat.SubjectPublicKeyInfo,
                )
            ).decode(),
        )
    ],
    WatchedPaths=["playbooks", "hosts", "ansible.cfg"],
)

import hashlib
import urllib.error
import urllib.request

from cryptography.hazmat.primitives.asymmetric import padding, rsa

cfg["ApprovedRevision"] = (
    subprocess.check_output(["git", "-C", "src", "rev-parse", "HEAD"]).decode().strip()
)
issuer = "http://127.0.0.1:8138"
cfg["Issuer"] = issuer
json.dump(cfg, open("config.json", "w"))
open("sign", "wb").write(
    key.private_bytes(
        serialization.Encoding.PEM,
        serialization.PrivateFormat.PKCS8,
        serialization.NoEncryption(),
    )
)
rsaKey = rsa.generate_private_key(public_exponent=65537, key_size=2048)


def enc(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def jwt(sub):
    raw = (
        enc(json.dumps(dict(kid="test", alg="RS256")).encode())
        + "."
        + enc(
            json.dumps(
                dict(sub=sub, iss=issuer, aud="web", exp=int(time.time()) + 600)
            ).encode()
        )
    )
    return (
        raw + "." + enc(rsaKey.sign(raw.encode(), padding.PKCS1v15(), hashes.SHA256()))
    )


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        d = (
            dict(issuer=issuer, jwks_uri=issuer + "/keys")
            if self.path != "/keys"
            else dict(
                keys=[
                    dict(
                        kid="test",
                        kty="RSA",
                        use="sig",
                        alg="RS256",
                        e="AQAB",
                        n=enc(
                            rsaKey.public_key().public_numbers().n.to_bytes(256, "big")
                        ),
                    )
                ]
            )
        )
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(d).encode())


server = http.server.HTTPServer(("127.0.0.1", 8138), Handler)
threading.Thread(target=server.serve_forever, daemon=True).start()
env = dict(
    os.environ,
    ASPNETCORE_URLS="http://127.0.0.1:8137",
    Auth__Authority=issuer,
    Auth__Audience="web",
    Runner__Subject="operator",
    Runner__Audience="lab",
    Runner__TokenSha256=hashlib.sha256(token.encode()).hexdigest(),
    Runner__SigningKeyPath=lab + "/sign",
    ConnectionStrings__MongoDB="mongodb://127.0.0.1:27017/runnerlab",
    Logging__LogLevel__Default="Warning",
)


def api():
    process = subprocess.Popen(["dotnet", "/lab/api/AnsibleUi.Web.dll"], env=env)
    for _ in range(120):
        if process.poll() is not None:
            raise RuntimeError("API exited before becoming ready")
        try:
            request("repository/status")
            return process
        except urllib.error.HTTPError:
            raise
        except urllib.error.URLError:
            time.sleep(0.25)
    raise TimeoutError("API did not start")


def request(path, body=None, sub="operator"):
    req = urllib.request.Request(
        "http://127.0.0.1:8137/api/" + path,
        data=None if body is None else json.dumps(body).encode(),
        headers={
            "Content-Type": "application/json",
            "Authorization": "Bearer " + jwt(sub),
        },
    )
    with urllib.request.urlopen(req, timeout=4) as response:
        return None if response.status == 204 else json.load(response)


web = api()
for path, body, sub, status in [
    ("runs", None, "wrong", 403),
    ("runner/acquire", {}, "operator", 401),
]:
    try:
        request(path, body, sub)
        raise Exception("unexpected access")
    except urllib.error.HTTPError as e:
        assert e.code == status, (e.code, e.read()[:200])
worker = subprocess.Popen(["dotnet", "/lab/runner/AnsibleUi.Runner.dll", "config.json"])
for i in range(20):
    time.sleep(0.5)
    if request("repository/status").get("revision"):
        break
print("PUBLISHED", request("playbooks"), flush=True)
run = request("runs", {"playbook": "playbooks/lab.yml"})
restarted = False
for i in range(32):
    time.sleep(0.5)
    state = request("runs/" + run["id"])
    if not restarted and state["status"] == "Running":
        web.kill()
        web.wait()
        time.sleep(6)
        web = api()
        restarted = True
    if state["status"] in ["Succeeded", "Failed", "Interrupted"]:
        break
print(state["status"], state["recap"], "runner-ok" in str(state["output"]), flush=True)
assert restarted and state["status"] == "Succeeded" and state["recap"]
assert "".join(state["output"]).count("runner-ok") == 1


def wait_status(run_id, expected):
    for _ in range(80):
        time.sleep(0.25)
        current = request("runs/" + run_id)
        if current["status"] == expected:
            return
    raise AssertionError((expected, current["status"]))


cancel = request("runs", {"playbook": "playbooks/lab.yml"})
wait_status(cancel["id"], "Running")
request("runs/" + cancel["id"] + "/cancel", {})
wait_status(cancel["id"], "Canceled")
stopped = request("runs", {"playbook": "playbooks/lab.yml"})
wait_status(stopped["id"], "Running")
worker.terminate()
worker.wait(timeout=20)
worker = subprocess.Popen(["dotnet", "/lab/runner/AnsibleUi.Runner.dll", "config.json"])
wait_status(stopped["id"], "Interrupted")
print("Cancellation and runner restart passed", flush=True)


def commit(path, content):
    with open("src/" + path, "a") as f:
        f.write(content)
    subprocess.run(
        f"cd src && git add . && git -c user.email=test@example.org -c user.name=test commit -qm 'Change {path}'",
        shell=True,
        check=True,
    )
    request("repository/synchronize", {})
    return (
        subprocess.check_output(["git", "-C", "src", "rev-parse", "HEAD"])
        .decode()
        .strip()
    )


def wait_repository(matches):
    for i in range(120):
        time.sleep(0.25)
        current = request("repository/status")
        if matches(current):
            return current
        # A publication already in progress swallows an earlier refresh request.
        if i % 20 == 19 and not current["isApproving"]:
            request("repository/synchronize", {})
    raise AssertionError(current)


def prove(pending, origin="http://localhost:8137"):
    client = json.dumps(
        dict(type="webauthn.get", challenge=pending["challenge"], origin=origin)
    ).encode()
    data = hashlib.sha256(b"localhost").digest() + b"\x1d" + bytes(4)
    signature = passkey.sign(
        data + hashlib.sha256(client).digest(), ec.ECDSA(hashes.SHA256())
    )
    return dict(
        challenge=pending["challenge"],
        credentialId="cGFzc2tleQ",
        clientData=enc(client),
        authenticatorData=enc(data),
        signature=enc(signature),
    )


def refused(path, body, status):
    try:
        request(path, body)
    except urllib.error.HTTPError as e:
        assert e.code == status, (e.code, e.read()[:200])
        return
    raise AssertionError("unexpected success: " + path)


# A change outside the watched paths needs nobody.
unwatched = commit("notes.md", "text\n")
wait_repository(lambda s: s["revision"] == unwatched and not s["pendingRevision"])

# A watched change blocks new Runs until a valid passkey proof reaches the worker.
watched = commit("playbooks/lab.yml", "    - ansible.builtin.debug: msg=approved\n")
state = wait_repository(lambda s: s["pendingRevision"] == watched)
assert state["revision"] == unwatched
checkout = ["git", "-C", "checkout", "rev-parse", "HEAD"]
assert subprocess.check_output(checkout).decode().strip() == unwatched
refused("runs", {"playbook": "playbooks/lab.yml"}, 409)
pending = request("repository/pending")
changes = json.loads(pending["content"])["changes"]
assert [c["subject"] for c in changes["commits"]] == [
    "Change playbooks/lab.yml"
]
assert "+    - ansible.builtin.debug: msg=approved" in changes["diff"]
request("repository/approve", prove(pending, origin="http://evil.test"))
for _ in range(120):
    time.sleep(0.25)
    renewed = request("repository/pending")
    if renewed["error"]:
        break
assert renewed["error"] == "Wrong origin", renewed["error"]
refused("repository/approve", prove(pending), 409)
request("repository/approve", prove(renewed))
wait_repository(lambda s: s["revision"] == watched and not s["pendingRevision"])
approved = request("runs", {"playbook": "playbooks/lab.yml"})
wait_status(approved["id"], "Succeeded")
assert "approved" in str(request("runs/" + approved["id"])["output"])
worker.terminate()
worker.wait(timeout=20)
published = request("repository/status")["lastSynchronizedAt"]
worker = subprocess.Popen(["dotnet", "/lab/runner/AnsibleUi.Runner.dll", "config.json"])
wait_repository(
    lambda s: s["lastSynchronizedAt"] > published
    and s["revision"] == watched
    and not s["pendingRevision"]
)
print("Passkey approval passed", flush=True)
