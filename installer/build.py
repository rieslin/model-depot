"""Build the Windows installer: gather everything into one staging folder laid out as it will be installed, pack each
part into a 7-Zip archive, and put the setup beside them.

    python installer\\build.py                  stage every part, then package
    python installer\\build.py --only llm       stage one part again (app, python, llm, workflows, setup)
    python installer\\build.py --package        package what is staged, without staging
    --settings <file>                          another build.local.json (the default is the one beside this script)
    --no-text-check                            package without the interface text check (copies of the repository
                                               that tests build from)

Packaging starts with the interface text check (product-text-check, the project's .claude/product-text.json): text
changed since its last check stops the build; a check that cannot run on this computer is mentioned and passed.

The paths of this computer (the portable ComfyUI the workflows are taken from, llama.cpp, the embeddable Python,
7-Zip, the C# compiler, where to stage and where to put the result) are read from installer\\build.local.json, which is
not in the repository; build.example.json shows its shape. What the package holds and the product's own values (folder
names, the oldest driver, the custom nodes the workflows use) are in installer\\build.json.

The package carries no ComfyUI and no models: Model Depot works with the ComfyUI on the computer, and the setup puts
the workflows into its workflow list.

The staging folder, as installed:
    app\\                Model Depot itself (the tracked files it runs from)
    python\\             the embeddable Python, with aiohttp and Pillow
    llm\\                llama.cpp's server, for the local language model (installed as llm\\llama.cpp)
    workflows\\          the default workflows (official templates), and the optional ones in their own folder
    ui\\                 the setup's page, with Model Depot's own app.css and fonts

The package (the output folder):
    Model Depot Setup.exe      the setup (installer\\setup)
    setup\\manifest.json       the parts: name, archive, where it goes, size unpacked, number of files
    setup\\<part>.7z           one archive per part
    setup\\7za.exe             7-Zip's standalone program, which the setup unpacks with
    setup\\ui\\                the setup's page
    Model Inbox\\              empty: model files put here are sorted into the library when Model Depot first runs
                               (its name is build.json's product.inbox_folder)
    parts.json                 each part's content fingerprint and part_version, carried from build to build (keep it)
    update\\                   what the window's update in parts downloads (app-base 04 sections 2, 3 and 6):
        <Name>-<version>-windows-x64-setup.exe          the setup, which carries the manifest, 7-Zip and its page
        <Name>-<part_version>-windows-x64-part-<part>.7z the parts (hard links to setup\\<part>.7z)
        latest.json                                    the update manifest, when build.json names update.urls
        latest.json.sig                                its signature, written by publish_update.py (not by the build)

A part's part_version is the version in which its content last changed: the same files give the same fingerprint
whatever their dates, so a part restaged without change keeps its archive, its part_version and its file name, and the
window does not download it again.
"""
import argparse
import datetime
import functools
import hashlib
import json
import math
import os
import re
import shutil
import stat
import subprocess
import sys
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
PARTS = ("app", "python", "llm", "workflows", "setup")
# the archives, in the order they are unpacked: (part, staged folder, where it goes)
ARCHIVES = (("app", "app", "app"), ("python", "python", "python"), ("llm", "llm", "llm"), ("workflows", "workflows", "workflows"))

# the optional workflows (installer\workflows\optional) go into this folder of ComfyUI's workflow list
OPTIONAL_FOLDER = "可选工作流"
# beside the package in the output folder: the parts' fingerprints and versions, and what an update downloads
LEDGER = "parts.json"
UPDATE_FOLDER = "update"
# the update manifest's format (app-base 04 section 2) and the one platform the window's kernel has
UPDATE_CONTRACT = 1
PLATFORM = "windows-x64"


@functools.lru_cache(maxsize=None)
def build_config():
    """installer\\build.json: what the package holds and the product's own values."""
    with open(os.path.join(HERE, "build.json"), encoding="utf-8") as f:
        return json.load(f)


def product():
    return build_config()["product"]


def custom_nodes():
    """The custom nodes the workflows use, by folder name: the setup lists those the ComfyUI lacks."""
    return tuple(product()["custom_nodes"])


def model_extensions():
    """What counts as a model file: ComfyUI's model extensions and the other model files (depot\\catalog\\comfyui.json)."""
    with open(os.path.join(REPO, "depot", "catalog", "comfyui.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    return sorted(set(catalog["model_extensions"]) | set(catalog["extra_extensions"]))


def copy_vc_runtime(folder):
    """The Visual C++ runtime files into a folder, where a program or library loaded from it finds them first."""
    runtime = build_config()["vc_runtime"]
    system = os.path.join(os.environ.get("SystemRoot", r"C:\Windows"), "System32")
    copied = 0
    for name in runtime["files"]:
        src = os.path.join(system, name)
        if os.path.isfile(src) and not os.path.isfile(os.path.join(folder, name)):
            shutil.copy2(src, os.path.join(folder, name))
            copied += 1
    missing = [n for n in runtime["required"] if not os.path.isfile(os.path.join(folder, n))]
    if missing:
        sys.exit("vc runtime: %s missing in %s and in System32" % (", ".join(missing), folder))
    return copied


def load_settings(path=None):
    path = path or os.path.join(HERE, "build.local.json")
    if not os.path.isfile(path):
        sys.exit("%s is missing; copy build.example.json and fill in this computer's paths" % path)
    with open(path, encoding="utf-8-sig") as f:
        s = json.load(f)
    for key in ("stage", "output", "comfyui", "llama_cpp", "python_embed_zip", "site_packages", "sevenzip", "csc"):
        if not s.get(key) or not os.path.isabs(s[key]):
            sys.exit("build.local.json: %s must be an absolute path" % key)
    s.setdefault("optional_workflows", os.path.join(HERE, "workflows", "optional"))
    s.setdefault("update_urls", list(build_config()["update"]["urls"]))
    s["settings_file"] = path
    return s


def say(text):
    print(text, flush=True)


def remove(path):
    """Delete a folder, read-only files included (a custom node's .git objects are read-only)."""
    def unlock(func, p, _exc):
        os.chmod(p, stat.S_IWRITE)
        func(p)
    shutil.rmtree(path, **({"onexc": unlock} if sys.version_info >= (3, 12) else {"onerror": unlock}))


def fresh(path):
    if os.path.isdir(path):
        remove(path)
    os.makedirs(path)


# What the build puts into the staging folder: a folder per part and the setup's page, a note beside a part that is
# packed, and what an earlier package staged there.
STAGED = ("app", "python", "llm", "workflows", "ui", "comfyui", "library")


def fresh_stage(s, name):
    """A part's folder in the staging folder, emptied. The staging folder must be the build's own first: one that holds
    anything else (a wrong path in the settings) is left as it is, and the build stops."""
    stage = s["stage"]
    if os.path.isdir(stage):
        foreign = sorted(n for n in os.listdir(stage)
                         if n.lower() not in STAGED and not (n.lower().endswith(".packed") and n.lower()[:-7] in STAGED))
        if foreign:
            sys.exit("%s: stage is %s, which holds what the build did not put there (%s). Nothing was deleted; name the "
                     "build's own staging folder, or an empty one." % (s.get("settings_file", "the settings"), stage, ", ".join(foreign[:8])))
    dst = os.path.join(stage, name)
    fresh(dst)
    return dst


def fresh_update(s):
    """The update folder of the output folder, emptied: only when all it holds are the files write_update puts there."""
    folder = os.path.join(s["output"], UPDATE_FOLDER)
    if os.path.isdir(folder):
        prefix = (product_info()["name"].replace(" ", "-") + "-").lower()
        foreign = sorted(n for n in os.listdir(folder)
                         if not (os.path.isfile(os.path.join(folder, n))
                                 # latest.json.sig: the signature publish_update.py writes beside the manifest
                                 and (n.lower() in ("latest.json", "latest.json.sig")
                                      or (n.lower().startswith(prefix) and n.lower().endswith((".7z", ".exe"))))))
        if foreign:
            sys.exit("%s: output is %s, whose %s folder holds what the build did not put there (%s). Nothing was deleted; "
                     "name the build's own output folder." % (s.get("settings_file", "the settings"), s["output"], UPDATE_FOLDER, ", ".join(foreign[:8])))
    fresh(folder)
    return folder


# ---- the parts ---------------------------------------------------------------------------------------------------
def stage_app(s):
    dst = fresh_stage(s, "app")
    listed = subprocess.run(["git", "-C", REPO, "ls-files", "-z"], capture_output=True, check=True).stdout
    names = [n.decode("utf-8") for n in listed.split(b"\0") if n]
    app = build_config()["app"]
    prefixes, files = tuple(app["prefixes"]), set(app["files"])
    count = 0
    for name in names:
        if not (name.startswith(prefixes) or name in files):
            continue
        target = os.path.join(dst, *name.split("/"))
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copy2(os.path.join(REPO, *name.split("/")), target)
        count += 1
    say("app: %d files" % count)


def stage_python(s):
    dst = fresh_stage(s, "python")
    with zipfile.ZipFile(s["python_embed_zip"]) as z:
        z.extractall(dst)
    pth = [n for n in os.listdir(dst) if n.endswith("._pth")]
    if len(pth) != 1:
        sys.exit("python: expected one ._pth file in the embeddable Python")
    # The embeddable Python looks only where its ._pth file says: add site-packages and let site run.
    with open(os.path.join(dst, pth[0]), "w", encoding="ascii") as f:
        f.write("%s.zip\n.\nLib\\site-packages\nimport site\n" % pth[0][:-5])
    site = os.path.join(dst, "Lib", "site-packages")
    shutil.copytree(s["site_packages"], site, ignore=shutil.ignore_patterns(*build_config()["python_leave_out"]))
    check = subprocess.run([os.path.join(dst, "python.exe"), os.path.join(REPO, "run.py"), "--check"],
                           capture_output=True, text=True)
    if check.returncode != 0:
        sys.exit("python: run.py --check failed:\n%s%s" % (check.stdout, check.stderr))
    say("python: " + check.stdout.strip().replace("\n", "; "))


def stage_llm(s):
    dst = fresh_stage(s, "llm")
    count = 0
    for name in os.listdir(s["llama_cpp"]):
        src = os.path.join(s["llama_cpp"], name)
        if not os.path.isfile(src):
            continue
        # the server and every library; llama.cpp's other programs are not needed
        if name.lower().endswith(".dll") or name.lower() in ("llama-server.exe", "license", "license.txt"):
            shutil.copy2(src, os.path.join(dst, name))
            count += 1
    if not os.path.isfile(os.path.join(dst, "llama-server.exe")):
        sys.exit("llm: llama-server.exe is not in %s" % s["llama_cpp"])
    count += copy_vc_runtime(dst)
    # llama.cpp's release archives carry no license file; its MIT license must travel with the binaries
    if not any(n.lower() in ("license", "license.txt") for n in os.listdir(dst)):
        shutil.copy2(os.path.join(HERE, "licenses", "llama.cpp LICENSE.txt"), os.path.join(dst, "LICENSE.txt"))
        count += 1
    version = subprocess.run([os.path.join(dst, "llama-server.exe"), "--version"], capture_output=True, text=True)
    say("llm: %d files, %s" % (count, (version.stdout + version.stderr).strip().splitlines()[0]))


def stage_workflows(s):
    dst = fresh_stage(s, "workflows")
    templates = os.path.join(s["comfyui"], build_config()["templates"])
    official = build_config()["official_workflows"]
    for src_name, name in official:
        src = os.path.join(templates, src_name)
        if not os.path.isfile(src):
            sys.exit("workflows: the template %s is not in this ComfyUI" % src_name)
        shutil.copy2(src, os.path.join(dst, name))
    extra_src = s["optional_workflows"]
    extra = sorted(n for n in os.listdir(extra_src) if n.endswith(".json")) if os.path.isdir(extra_src) else []
    if extra:
        os.makedirs(os.path.join(dst, OPTIONAL_FOLDER))
        for name in extra:
            shutil.copy2(os.path.join(extra_src, name), os.path.join(dst, OPTIONAL_FOLDER, name))
    renamed = sum(place_by_norm(os.path.join(here, n)) for here, _d, names in os.walk(dst) for n in names if n.endswith(".json"))
    say("workflows: %d official, %d optional; %d file references point into the norm's sub-folders"
        % (len(official), len(extra), renamed))


def norm_names():
    """{official file name: the name ComfyUI lists it by on Windows once the folder norm has placed it}: a file the
    companions list puts in a sub-folder (the prompt enhancers, in text_encoders\\pe) is "pe\\<name>"; an official
    diffusion model or LoRA of a base model is in that base model's sub-folder ("moss\\<name>", the families catalog's
    folder; the types are advanced downloads.family_folder_types)."""
    def load(*parts):
        with open(os.path.join(REPO, "depot", *parts), encoding="utf-8") as f:
            return json.load(f)
    rows = load("companions.json")["files"]
    fams = load("catalog", "families.json")["families"]
    downloads = load("advanced.json")["downloads"]
    types = set(downloads["family_folder_types"]["value"])
    upscalers = set(downloads["upscale_families"]["value"])
    moved = {}
    for r in rows:
        if r.get("subfolder"):
            moved[r["name"]] = r["subfolder"] + "\\" + r["name"]
    for r in rows:
        if r["name"] not in moved and r["directory"] in types and r["family"] in fams and r["family"] not in upscalers:
            moved[r["name"]] = (fams[r["family"]].get("folder") or r["family"]) + "\\" + r["name"]
    return moved


def place_by_norm(path):
    """Point a workflow at the folder norm (norm_names). Returns the references changed."""
    moved = norm_names()
    with open(path, encoding="utf-8") as f:
        doc = json.load(f)
    changed = [0]

    def walk(value):
        if isinstance(value, dict):
            return {k: walk(v) for k, v in value.items()}
        if isinstance(value, list):
            return [walk(v) for v in value]
        if isinstance(value, str) and value in moved:
            changed[0] += 1
            return moved[value]
        return value
    doc = walk(doc)
    if changed[0]:
        with open(path, "w", encoding="utf-8") as f:
            json.dump(doc, f, ensure_ascii=False, indent=2)
    return changed[0]


def stage_setup(s):
    """The setup's page with Model Depot's own style sheet and fonts. The setup itself is compiled when packaging: it
    carries the package's manifest."""
    dst = fresh_stage(s, "ui")
    shutil.copytree(os.path.join(HERE, "setup", "ui"), dst, dirs_exist_ok=True)
    shutil.copy2(os.path.join(REPO, "web", "app.css"), os.path.join(dst, "app.css"))
    shutil.copytree(os.path.join(REPO, "web", "fonts"), os.path.join(dst, "fonts"))
    say("setup: page ready")


# ---- the package -----------------------------------------------------------------------------------------------------
def version():
    with open(os.path.join(REPO, "depot", "__init__.py"), encoding="utf-8") as f:
        return re.search(r'__version__ = "([^"]+)"', f.read()).group(1)


def comfyui_version(s):
    with open(os.path.join(s["comfyui"], "ComfyUI", "comfyui_version.py"), encoding="utf-8") as f:
        return re.search(r'__version__ = "([^"]+)"', f.read()).group(1)


def tree_size(folder):
    """(bytes, files, latest change in nanoseconds) of everything under a folder."""
    total = files = latest = 0
    for current, _dirs, names in os.walk(folder):
        for name in names:
            st = os.stat(os.path.join(current, name))
            total += st.st_size
            files += 1
            latest = max(latest, st.st_mtime_ns)
    return total, files, latest


def earlier_workflows():
    with open(os.path.join(HERE, "workflows", "shipped-before.json"), encoding="utf-8") as f:
        return json.load(f)["files"]


def manifest_product():
    """The product's values as the setup (Engine.cs) and its page take them from the manifest."""
    values = dict(product())
    values["model_extensions"] = model_extensions()
    return values


def notes_values(installed_bytes):
    """What fills the placeholders of the notes beside the setup (installer\\package\\*.txt)."""
    p = product()
    return {"inbox": p["inbox_folder"], "min_driver": p["min_driver"], "min_gpu": p["min_gpu"],
            # in the unit Windows shows free space in, rounded up
            "install_gb": math.ceil(installed_bytes / 1024 ** 3)}


def fill(text, values):
    for key, value in values.items():
        text = text.replace("{%s}" % key, str(value))
    left = sorted(set(re.findall(r"\{[a-z_]+\}", text)))
    if left:
        sys.exit("package notes: %s not filled" % ", ".join(left))
    return text


def file_sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def content_fingerprint(folder):
    """sha256 over every folder's and file's relative path and every file's size and content: the same files give the
    same value whatever their dates (a restaged part keeps its part_version)."""
    entries = []
    for current, dirs, names in os.walk(folder):
        for name in dirs:
            entries.append((os.path.relpath(os.path.join(current, name), folder).replace("\\", "/") + "/", None))
        for name in names:
            path = os.path.join(current, name)
            entries.append((os.path.relpath(path, folder).replace("\\", "/"), path))
    total = hashlib.sha256()
    for rel, path in sorted(entries):
        line = rel + "\n" if path is None else "%s\0%d\0%s\n" % (rel, os.path.getsize(path), file_sha256(path))
        total.update(line.encode("utf-8"))
    return total.hexdigest()


def read_ledger(out):
    try:
        with open(os.path.join(out, LEDGER), encoding="utf-8") as f:
            return json.load(f).get("parts", {})
    except (OSError, ValueError):
        return {}


def write_ledger(out, parts):
    path = os.path.join(out, LEDGER)
    with open(path + ".tmp", "w", encoding="utf-8") as f:
        json.dump({"_about": "Written by installer\\build.py: each part's content fingerprint, part_version and archive, "
                             "carried from build to build so that an unchanged part keeps its part_version",
                   "parts": parts}, f, ensure_ascii=False, indent=1)
    os.replace(path + ".tmp", path)


def plan_part(entry, stamp, fingerprint_of, current_version, archive_size):
    """What packing one part needs, from its ledger entry: (fingerprint, part_version, repack). The fingerprint is taken
    again only when the staged folder's size, number of files or latest change differ from the entry's stamp. The archive
    is kept, with its part_version, when the content is the same and the archive is still the one the entry describes;
    otherwise it is made again and the part takes the current version."""
    entry = entry or {}
    fingerprint = entry.get("fingerprint") if entry.get("stamp") == stamp and entry.get("fingerprint") else fingerprint_of()
    keep = (fingerprint == entry.get("fingerprint") and archive_size is not None and archive_size == entry.get("size")
            and entry.get("part_version") and entry.get("sha256"))
    return fingerprint, (entry["part_version"] if keep else current_version), not keep


def product_info():
    with open(os.path.join(REPO, "product.json"), encoding="utf-8") as f:
        return json.load(f)


def update_file_name(kind, version_text, ext):
    """<Name>-<version>-windows-x64-<kind>.<ext> (app-base 04 section 3): the product's name with hyphens for spaces."""
    return "%s-%s-%s-%s.%s" % (product_info()["name"].replace(" ", "-"), version_text, PLATFORM, kind, ext)


def link_or_copy(src, dst):
    if os.path.exists(dst):
        os.remove(dst)
    try:
        os.link(src, dst)
    except OSError:
        shutil.copy2(src, dst)


def update_manifest(version_text, installer, parts, urls, released):
    """The update manifest (app-base 04 sections 2 and 6): the setup as the installer entry, every part with its
    part_version. installer: {file, size, sha256}; parts: [{name, part_version, file, size, sha256, fingerprint}]; urls:
    the folders the files are downloaded from."""
    def where(file):
        return [u.rstrip("/") + "/" + file for u in urls]
    packages = [{"platform": PLATFORM, "kind": "part", "install": "installer", "part": "setup", "part_version": version_text,
                 "file": installer["file"], "size": installer["size"], "sha256": installer["sha256"], "urls": where(installer["file"])}]
    for p in parts:
        packages.append({"platform": PLATFORM, "kind": "part", "part": p["name"], "part_version": p["part_version"],
                         "file": p["file"], "size": p["size"], "sha256": p["sha256"], "urls": where(p["file"]),
                         "fingerprint": p["fingerprint"]})
    return {"contract": UPDATE_CONTRACT, "product": product_info()["id"], "channel": build_config()["update"]["channel"],
            "version": version_text, "released": released, "packages": packages}


def write_update(s, setup_dir, setup_exe, parts):
    """The update folder: the setup and the parts under their update names, and latest.json when there is somewhere to
    download them from (build.json update.urls, or update_urls in the settings)."""
    folder = fresh_update(s)
    v = version()
    installer = {"file": update_file_name("setup", v, "exe"), "size": os.path.getsize(setup_exe), "sha256": file_sha256(setup_exe)}
    link_or_copy(setup_exe, os.path.join(folder, installer["file"]))
    listed = []
    for p in parts:
        file = update_file_name("part-" + p["name"], p["part_version"], "7z")
        link_or_copy(os.path.join(setup_dir, p["file"]), os.path.join(folder, file))
        listed.append({"name": p["name"], "part_version": p["part_version"], "file": file, "size": p["packed"],
                       "sha256": p["sha256"], "fingerprint": p["fingerprint"]})
    urls = s.get("update_urls") or []
    if not urls:
        say("update: %s (latest.json not written: build.json names no update.urls yet)" % folder)
        return
    released = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    with open(os.path.join(folder, "latest.json"), "w", encoding="utf-8") as f:
        json.dump(update_manifest(v, installer, listed, urls, released), f, ensure_ascii=False, indent=1)
    say("update: %s, parts %s" % (folder, ", ".join("%s %s" % (p["name"], p["part_version"]) for p in listed)))


def package(s):
    out = s["output"]
    setup_dir = os.path.join(out, "setup")
    os.makedirs(setup_dir, exist_ok=True)
    seven = s["sevenzip"]
    ledger = read_ledger(out)
    parts = []
    # the archives and ledger entries of parts the package no longer has (its ComfyUI and model library before 0.6.9)
    current = {name for name, _staged, _target in ARCHIVES}
    for name in [n for n in ledger if n not in current]:
        del ledger[name]
    for name in os.listdir(setup_dir):
        if name.lower().endswith(".7z") and name[:-3] not in current:
            os.remove(os.path.join(setup_dir, name))
            say("removed %s: the package no longer has that part" % name)
    write_ledger(out, ledger)
    for name, staged, target in ARCHIVES:
        folder = os.path.join(s["stage"], staged)
        size, files, latest = tree_size(folder)
        archive = os.path.join(setup_dir, name + ".7z")
        stamp = "%d %d %d" % (size, files, latest)
        fingerprint, part_version, repack = plan_part(ledger.get(name), stamp, functools.partial(content_fingerprint, folder),
                                                      version(), os.path.getsize(archive) if os.path.isfile(archive) else None)
        if repack:
            if os.path.isfile(archive):
                os.remove(archive)
            say("packing %s (%.2f GB, %d files) ..." % (name, size / 1e9, files))
            subprocess.run([seven, "a", "-t7z", "-m0=lzma2", "-mx=7", "-mmt=on", "-bso0", "-bsp0", archive,
                            os.path.join(folder, "*")], check=True)
            sha = file_sha256(archive)
        else:
            sha = ledger[name]["sha256"]
        ledger[name] = {"stamp": stamp, "fingerprint": fingerprint, "part_version": part_version,
                        "size": os.path.getsize(archive), "sha256": sha}
        write_ledger(out, ledger)
        parts.append({"name": name, "file": name + ".7z", "target": target, "bytes": size, "files": files,
                      "packed": os.path.getsize(archive), "part_version": part_version, "sha256": sha,
                      "fingerprint": fingerprint})
    workflows = os.path.join(s["stage"], "workflows")
    optional = os.path.join(workflows, OPTIONAL_FOLDER)
    node_names = sorted(custom_nodes(), key=str.lower)
    manifest = {
        # comfyui: the version the workflows are made for (the ComfyUI they are taken from); the setup notes an older one
        "version": version(), "comfyui": comfyui_version(s), "parts": parts,
        # the setup compares the ComfyUI's custom nodes with these folder names
        "custom_node_names": node_names,
        # the workflow files 0.6.0 and 0.6.1 wrote without recording them: an update replaces one still unchanged
        "earlier_workflow_files": earlier_workflows(),
        "counts": {
            "custom_nodes": len(node_names),
            "official": sum(1 for n in os.listdir(workflows) if n.endswith(".json")),
            "optional": sum(1 for n in os.listdir(optional) if n.endswith(".json")) if os.path.isdir(optional) else 0,
        },
        # folder names, the oldest driver and cards, the launchers, what a model file is, the custom nodes' words
        "product": manifest_product(),
    }
    manifest_path = os.path.join(setup_dir, "manifest.json")
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, ensure_ascii=False, indent=1)
    # the setup carries this manifest, 7-Zip and its page: run from the window's updates folder it has nothing beside it
    subprocess.run([sys.executable, os.path.join(HERE, "compile.py"), "setup", "--settings", s["settings_file"],
                    "--manifest", manifest_path], check=True)
    setup_exe = os.path.join(HERE, "setup", "bin", "ModelDepotSetup.exe")
    shutil.copy2(seven, os.path.join(setup_dir, "7za.exe"))
    licence = os.path.join(os.path.dirname(os.path.dirname(seven)), "License.txt")
    if os.path.isfile(licence):
        shutil.copy2(licence, os.path.join(setup_dir, "7-Zip License.txt"))
    if os.path.isdir(os.path.join(setup_dir, "ui")):
        shutil.rmtree(os.path.join(setup_dir, "ui"))
    shutil.copytree(os.path.join(s["stage"], "ui"), os.path.join(setup_dir, "ui"))
    shutil.copy2(setup_exe, os.path.join(out, "Model Depot Setup.exe"))
    # the folder for model files to sort; a "models" left by an older build is taken away when empty
    os.makedirs(os.path.join(out, product()["inbox_folder"]), exist_ok=True)
    old = os.path.join(out, "models")
    if os.path.isdir(old) and not os.listdir(old):
        os.rmdir(old)
    installed = sum(p["bytes"] for p in parts)
    for name in os.listdir(os.path.join(HERE, "package")):
        src, dst = os.path.join(HERE, "package", name), os.path.join(out, name)
        if name.lower().endswith(".txt"):
            with open(src, encoding="utf-8", newline="") as f:
                text = fill(f.read(), notes_values(installed))
            with open(dst, "w", encoding="utf-8", newline="") as f:
                f.write(text)
        else:
            shutil.copy2(src, dst)
    for name in build_config()["package_licenses"]:
        shutil.copy2(os.path.join(REPO, name), os.path.join(out, name))
    total = 0
    for current, _dirs, names in os.walk(out):
        total += sum(os.path.getsize(os.path.join(current, n)) for n in names)
    say("done: %s (%.2f GB; %.2f GB once installed)" % (out, total / 1e9, installed / 1e9))
    write_update(s, setup_dir, setup_exe, parts)


def text_check():
    """The interface text check, before anything is staged or packed: exit code 3 (text changed since its last check)
    stops the build with the check's words; a check that cannot run here (2, or no node or script) is mentioned."""
    script = os.path.join(os.path.expanduser("~"), ".claude", "skills", "product-text-check", "scripts", "text-check.mjs")
    node = shutil.which("node")
    if not node or not os.path.isfile(script):
        say("text check: not on this computer, skipped")
        return
    result = subprocess.run([node, script, "status", "--project", REPO], capture_output=True, text=True, encoding="utf-8")
    if result.returncode == 3:
        sys.exit("the interface text has changed since its last check (run product-text-check):\n" + result.stdout + result.stderr)
    if result.returncode != 0:
        say("text check: did not run (exit %d): %s" % (result.returncode, " ".join((result.stdout + result.stderr).strip().splitlines()[-1:])))
        return
    say("text check: passed")


def main():
    parser = argparse.ArgumentParser(description="Build the Model Depot installer")
    parser.add_argument("--only", choices=PARTS, action="append", help="stage only this part (repeatable)")
    parser.add_argument("--package", action="store_true", help="package what is staged, without staging")
    parser.add_argument("--settings", help="another build.local.json")
    parser.add_argument("--no-text-check", action="store_true", help="skip the interface text check (test builds)")
    args = parser.parse_args()
    s = load_settings(os.path.abspath(args.settings) if args.settings else None)
    if (args.package or not args.only) and not args.no_text_check:
        text_check()
    if not args.package:
        for part in args.only or PARTS:
            globals()["stage_" + part](s)
    if args.package or not args.only:
        package(s)


if __name__ == "__main__":
    main()
