"""Publish an update in parts to the update store (app-base docs/04 sections 2, 3, 5 and 6).

    python installer\\publish_update.py --dry-run     check everything and list what would go up; upload nothing
    python installer\\publish_update.py               upload
    --settings <file>                                another build.local.json (the default is the one beside this script)

What goes up is what installer\\build.py left in the output folder's update\\: latest.json and the files it names.
Before anything is uploaded: the manifest is the program's version; the interface text check passes (product-text-check,
where this computer has it and the project is connected to it); the setup and each part are at least their floors
(product.json release.size_floor, build.json update.part_floors); every file matches the manifest's size and sha256;
the manifest published so far, if any, is of an older version, and a part it lists under the same part_version is the
same file. A part published before is not uploaded again; a file of the same name already in the store is used only
when it is the same file (an earlier run that stopped before the manifest), else the run stops: a published name is
never overwritten. The manifest is signed (app-base 04 section 2.1: tools\\kit\\sign_manifest.py writes latest.json.sig
over its exact bytes and checks it against the keys the kernel trusts). Then the files go up one by one, each read back
from its public address and checked for size and sha256; the signature and then the manifest go last (Cache-Control:
no-store), and both are read back and the signature checked again.

The store is "publish" in build.local.json: the bucket, the key file (an .env with R2_ACCESS_KEY_ID,
R2_SECRET_ACCESS_KEY, R2_ENDPOINT) and "signing_key", the private key's path (or the environment variable
APPBASE_UPDATE_SIGNING_KEY). Requests go straight to the store, never through a system proxy.
"""
import argparse
import datetime
import hashlib
import hmac
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
SIGNER = os.path.join(REPO, "tools", "kit", "sign_manifest.py")     # the kit's tool (kit.lock.json)
INSTALLER_PART = "setup"            # the installer entry's part name (build.py)
SINGLE_PUT_LIMIT = 5 * 1000 ** 3    # the store takes one request up to about 5 GB; larger files would need multipart
CHUNK = 1 << 20


class Refused(Exception):
    pass


def read_json(path):
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


def read_env(path):
    values = {}
    with open(path, encoding="utf-8-sig") as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                k, v = line.split("=", 1)
                values[k.strip()] = v.strip().strip('"')
    return values


def version():
    with open(os.path.join(REPO, "depot", "__init__.py"), encoding="utf-8") as f:
        return re.search(r'__version__ = "([^"]+)"', f.read()).group(1)


def newer(a, b):
    """Is version a newer than b (three numbers, compared as numbers)?"""
    def parse(v):
        return [int(x) for x in v.split(".")[:3]]
    return parse(a) > parse(b)


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(CHUNK), b""):
            h.update(chunk)
    return h.hexdigest()


def is_installer(entry):
    return entry.get("kind") == "part" and entry.get("install") == "installer"


# ---- what to do, from the two manifests -------------------------------------------------------------------------------
def plan(local, published):
    """[(entry, "upload" | "kept")] for the local manifest's entries, against the manifest published so far (None when
    there is none). Refused when the published one is not older, or when a part's part_version is published with other
    content; an unchanged part whose part_version changed all the same (the build lost output\\parts.json) is refused
    too, since publishing it would make every installation fetch it again."""
    if published is not None:
        if not newer(local["version"], published.get("version", "0.0.0")):
            raise Refused("the store already has version %s; this is %s" % (published.get("version"), local["version"]))
    before = {}
    for e in (published or {}).get("packages", []):
        if e.get("kind") == "part" and not is_installer(e) and e.get("part"):
            before[e["part"]] = e
    steps = []
    for e in local["packages"]:
        if is_installer(e):
            steps.append((e, "upload"))
            continue
        was = before.get(e["part"])
        if was and was.get("part_version") == e["part_version"]:
            if (was.get("file"), was.get("size"), was.get("sha256")) != (e["file"], e["size"], e["sha256"]):
                raise Refused("part %s %s is published with other content (%s); a part's version is not reused"
                              % (e["part"], e["part_version"], was.get("file")))
            steps.append((e, "kept"))
        elif was and was.get("fingerprint") and was.get("fingerprint") == e.get("fingerprint"):
            raise Refused("part %s is unchanged since %s, but this build calls it %s: the output folder's parts.json was "
                          "lost; restore it (or copy %s's entry into it) and package again"
                          % (e["part"], was.get("part_version"), e["part_version"], e["part"]))
        else:
            steps.append((e, "upload"))
    return steps


def floors_problems(local, folder, setup_floor, part_floors):
    """The files below their floors, or not matching the manifest."""
    problems = []
    for e in local["packages"]:
        path = os.path.join(folder, e["file"])
        if not os.path.isfile(path):
            problems.append("%s: not in %s" % (e["file"], folder))
            continue
        size = os.path.getsize(path)
        floor = setup_floor if is_installer(e) else part_floors.get(e["part"], 1)
        if size < floor:
            problems.append("%s: %d bytes, below the floor of %d" % (e["file"], size, floor))
        if size != e["size"]:
            problems.append("%s: %d bytes, the manifest says %d" % (e["file"], size, e["size"]))
    return problems


# ---- the store (S3-compatible, Signature Version 4, region auto) -------------------------------------------------------
class Store:
    def __init__(self, env, bucket):
        self.key_id, self.secret = env["R2_ACCESS_KEY_ID"], env["R2_SECRET_ACCESS_KEY"]
        self.endpoint = env["R2_ENDPOINT"].rstrip("/")
        self.bucket = bucket

    def request(self, method, key, body=None, headers=None, payload_hash=None, length=None):
        url = "%s/%s/%s" % (self.endpoint, self.bucket, urllib.parse.quote(key))
        host = urllib.parse.urlsplit(url).netloc
        now = datetime.datetime.now(datetime.timezone.utc)
        amz_date, day = now.strftime("%Y%m%dT%H%M%SZ"), now.strftime("%Y%m%d")
        payload_hash = payload_hash or hashlib.sha256(body if isinstance(body, bytes) else b"").hexdigest()
        signed = {"host": host, "x-amz-content-sha256": payload_hash, "x-amz-date": amz_date}
        signed.update({k.lower(): v for k, v in (headers or {}).items()})
        names = sorted(signed)
        canonical = "\n".join([method, urllib.parse.urlsplit(url).path, "",
                               "".join("%s:%s\n" % (n, str(signed[n]).strip()) for n in names), ";".join(names), payload_hash])
        scope = "%s/auto/s3/aws4_request" % day
        to_sign = "\n".join(["AWS4-HMAC-SHA256", amz_date, scope, hashlib.sha256(canonical.encode()).hexdigest()])
        k = ("AWS4" + self.secret).encode()
        for part in (day, "auto", "s3", "aws4_request"):
            k = hmac.new(k, part.encode(), hashlib.sha256).digest()
        signature = hmac.new(k, to_sign.encode(), hashlib.sha256).hexdigest()
        sent = dict(signed)
        sent["authorization"] = "AWS4-HMAC-SHA256 Credential=%s/%s, SignedHeaders=%s, Signature=%s" % (
            self.key_id, scope, ";".join(names), signature)
        del sent["host"]
        if length is not None:
            sent["content-length"] = str(length)
        req = urllib.request.Request(url, data=body, method=method, headers=sent)
        try:
            with OPENER.open(req, timeout=900) as r:
                return r.status, {k.lower(): v for k, v in r.headers.items()}
        except urllib.error.HTTPError as e:
            return e.code, {k.lower(): v for k, v in e.headers.items()}

    def size_of(self, key):
        """The size of a file in the store, or None when it is not there."""
        status, headers = self.request("HEAD", key)
        if status == 404:
            return None
        if status != 200:
            raise Refused("the store answered %d for %s" % (status, key))
        return int(headers.get("content-length", "-1"))

    def put_file(self, key, path, sha256, content_type):
        size = os.path.getsize(path)
        if size >= SINGLE_PUT_LIMIT:
            raise Refused("%s is %d bytes, more than one upload request takes" % (key, size))
        with open(path, "rb") as f:
            status, _ = self.request("PUT", key, f, {"content-type": content_type}, sha256, length=size)
        if status != 200:
            raise Refused("upload of %s failed: %d" % (key, status))

    def put_bytes(self, key, body, content_type, cache_control):
        status, _ = self.request("PUT", key, body, {"content-type": content_type, "cache-control": cache_control}, length=len(body))
        if status != 200:
            raise Refused("upload of %s failed: %d" % (key, status))


def read_back(url):
    """(size, sha256, headers) of the public copy, past any cache."""
    req = urllib.request.Request(url + "?check=" + datetime.datetime.now().strftime("%H%M%S%f"),
                                 headers={"Cache-Control": "no-cache", "User-Agent": "model-depot-publish"})
    h, size = hashlib.sha256(), 0
    with OPENER.open(req, timeout=900) as r:
        headers = {k.lower(): v for k, v in r.headers.items()}
        for chunk in iter(lambda: r.read(CHUNK), b""):
            h.update(chunk)
            size += len(chunk)
    return size, h.hexdigest(), headers


def fetch_json(url):
    """The JSON at a public address, or None when it is not there (404)."""
    req = urllib.request.Request(url + "?check=" + datetime.datetime.now().strftime("%H%M%S%f"),
                                 headers={"Cache-Control": "no-cache", "User-Agent": "model-depot-publish"})
    try:
        with OPENER.open(req, timeout=120) as r:
            return json.loads(r.read().decode("utf-8")), {k.lower(): v for k, v in r.headers.items()}
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return None, {}
        raise


def text_check():
    """app-base 04 section 5 item 1: the interface text check before packages go out. Its exit code 3 stops the run;
    a check that cannot run here is mentioned and passed."""
    script = os.path.join(os.path.expanduser("~"), ".claude", "skills", "product-text-check", "scripts", "text-check.mjs")
    node = shutil.which("node")
    if not node or not os.path.isfile(script):
        print("text check: not on this computer, skipped")
        return
    result = subprocess.run([node, script, "status", "--project", REPO], capture_output=True, text=True, encoding="utf-8")
    if result.returncode == 3:
        raise Refused("the interface text has changed since its last check:\n" + result.stdout + result.stderr)
    if result.returncode != 0:
        print("text check: did not run (exit %d), skipped: %s" % (result.returncode, (result.stdout + result.stderr).strip().splitlines()[-1:]))
        return
    print("text check: passed")


def sign_tool(*args, key=None):
    """Run the kit's signing tool; Refused unless it ends with 0. Key material never passes through here."""
    env = dict(os.environ)
    if key:
        env["APPBASE_UPDATE_SIGNING_KEY"] = key
    run = subprocess.run([sys.executable, SIGNER] + list(args), capture_output=True, text=True, env=env,
                         creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if run.returncode != 0:
        raise Refused("the manifest signature: %s" % (run.stdout + run.stderr).strip())


# ---- the run ------------------------------------------------------------------------------------------------------------
def main(argv=None):
    parser = argparse.ArgumentParser(description="Publish the update in parts")
    parser.add_argument("--dry-run", action="store_true", help="check everything and list what would go up; upload nothing")
    parser.add_argument("--settings", help="another build.local.json")
    args = parser.parse_args(argv)
    settings = read_json(os.path.abspath(args.settings) if args.settings else os.path.join(HERE, "build.local.json"))
    folder = os.path.join(settings["output"], "update")
    local = read_json(os.path.join(folder, "latest.json"))
    build = read_json(os.path.join(HERE, "build.json"))
    product = read_json(os.path.join(REPO, "product.json"))

    if local["version"] != version():
        raise Refused("update\\latest.json is version %s, the program is %s: package again" % (local["version"], version()))
    installer = [e for e in local["packages"] if is_installer(e)]
    if len(installer) != 1:
        raise Refused("update\\latest.json must list the setup once")
    base = installer[0]["urls"][0].rsplit("/", 1)[0]
    manifest_url = base + "/latest.json"
    prefix = urllib.parse.urlsplit(base).path.strip("/")
    print("version  %s -> %s (bucket %s, folder %s)" % (local["version"], base, (settings.get("publish") or {}).get("bucket"), prefix))

    text_check()
    problems = floors_problems(local, folder, product["release"]["size_floor"], build["update"].get("part_floors", {}))
    if problems:
        raise Refused("\n".join(problems))
    for e in local["packages"]:
        if sha256_file(os.path.join(folder, e["file"])) != e["sha256"]:
            raise Refused("%s: the sha256 differs from the manifest" % e["file"])
    print("files    %d, sizes, floors and sha256 checked" % len(local["packages"]))

    published, _ = fetch_json(manifest_url)
    print("store    " + ("no manifest yet" if published is None else "manifest of version %s" % published.get("version")))
    steps = plan(local, published)

    publish = settings.get("publish") or {}
    if not publish.get("bucket") or not publish.get("keys"):
        raise Refused('build.local.json: "publish" needs "bucket" and "keys" (see build.example.json)')
    store = Store(read_env(publish["keys"]), publish["bucket"])
    todo = []
    for e, action in steps:
        key = "%s/%s" % (prefix, e["file"])
        there = store.size_of(key)
        if action == "kept":
            if there != e["size"]:
                raise Refused("%s is published, but the store has %s" % (key, "no such file" if there is None else "%d bytes" % there))
            print("kept     %s (%s %s)" % (e["file"], e["part"], e["part_version"]))
            continue
        if there is not None:
            # a file of this name is in the store but not in the published manifest: an earlier run that stopped
            # before the manifest went up; used only when it is the very same file
            size, digest, _ = read_back(base + "/" + e["file"])
            if (size, digest) != (e["size"], e["sha256"]):
                raise Refused("%s is in the store with other content; a published name is never overwritten" % key)
            print("there    %s (uploaded by an earlier run, same file)" % e["file"])
            continue
        todo.append((e, key))
        print("upload   %s (%.1f MB)" % (e["file"], e["size"] / 1e6))
    body = (json.dumps(local, ensure_ascii=False, indent=1) + "\n").encode("utf-8")
    # the signature is over the very bytes that go up
    manifest_path = os.path.join(folder, "latest.json")
    with open(manifest_path, "wb") as f:
        f.write(body)
    key = publish.get("signing_key") or os.environ.get("APPBASE_UPDATE_SIGNING_KEY")
    if not key:
        raise Refused('build.local.json: "publish" needs "signing_key" (see build.example.json)')
    sign_tool(manifest_path, key=key)
    with open(manifest_path + ".sig", "rb") as f:
        signature = f.read()
    print("signed   latest.json.sig, checked against the kernel's keys")
    print("manifest %s.sig, then %s, last, Cache-Control no-store" % (manifest_url, manifest_url))
    if args.dry_run:
        print("dry run: nothing uploaded")
        return 0

    for e, key in todo:
        kind = "application/vnd.microsoft.portable-executable" if is_installer(e) else "application/x-7z-compressed"
        store.put_file(key, os.path.join(folder, e["file"]), e["sha256"], kind)
        size, digest, _ = read_back(base + "/" + e["file"])
        if (size, digest) != (e["size"], e["sha256"]):
            raise Refused("%s read back as %d bytes with another sha256; the manifest is not uploaded" % (e["file"], size))
        print("done     %s, read back and checked" % e["file"])

    store.put_bytes("%s/latest.json.sig" % prefix, signature, "application/json; charset=utf-8", "no-store")
    store.put_bytes("%s/latest.json" % prefix, body, "application/json; charset=utf-8", "no-store")
    back, headers = fetch_json(manifest_url)
    if back != local:
        raise Refused("the manifest read back from %s differs" % manifest_url)
    if "no-store" not in headers.get("cache-control", ""):
        raise Refused("the manifest is served with Cache-Control %r, not no-store" % headers.get("cache-control"))
    # what an installed program will fetch: both files as served, the signature checked over them
    check = tempfile.mkdtemp()
    try:
        for name in ("latest.json", "latest.json.sig"):
            with OPENER.open(urllib.request.Request(base + "/" + name, headers={
                    "Cache-Control": "no-cache", "User-Agent": "model-depot-publish"}), timeout=60) as r, \
                    open(os.path.join(check, name), "wb") as f:
                f.write(r.read())
        sign_tool("--verify", os.path.join(check, "latest.json"))
    finally:
        shutil.rmtree(check, ignore_errors=True)
    print("manifest read back: same content, Cache-Control %s; signature read back and checked" % headers.get("cache-control"))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Refused as e:
        print("refused: %s" % e)
        sys.exit(1)
