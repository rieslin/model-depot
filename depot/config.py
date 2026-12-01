"""Settings. One JSON file, config.json, in the data folder; nothing about a particular computer lives in the code.

The file is written by the setup wizard and the settings page. Secrets in it (the civitai key when the user typed
it in, the remote-access key) never leave through the API: public() strips them.
"""
import copy
import json
import logging
import os
import re
import time
import uuid

from . import advanced, netroute
from .store import patiently

log = logging.getLogger("depot.config")

SCHEMA = 2      # 2 (2026-10-23): "system" became the network default; a saved "direct" without a proxy moves to it
DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 8194
CIVITAI_SITES = ("https://civitai.red", "https://civitai.com")   # asked in this order: .red carries everything
LANGS = ("zh", "en")
TOKEN_SOURCES = ("none", "value", "env_file")
NETWORK_MODES = ("system", "direct", "proxy")   # system: the proxy Windows is set to use, read at each request
THEMES = ("system", "dark", "light")             # system: follows Windows' light or dark setting
# Windows 11's material behind the Windows app (the kit's shell.window.backdrop); acrylic is the user's choice
BACKDROPS = ("none", "mica", "acrylic")
_LOOK_RE = re.compile(r"^[a-z0-9_-]{1,32}$")    # a background's id in catalog/looks.json
READER_MODES = ("rules", "managed", "endpoint")
DEFAULT_ENV_VAR = "CIVITAI_TOKEN"     # the variable a .env file is read for, unless the settings name another

# Waits before each new try at reading a settings file another program holds open. In the code because the advanced
# settings are in that very file.
_READ_WAITS = (0.1, 0.2, 0.5, 1, 2)
_ASIDE_SUFFIX = ".unreadable"           # the name a settings file that could not be read is kept under
MAX_HASH_WORKERS = 8                    # threads; library.py sizes its pool by it
CONTEXT_RANGE = (2048, 131072)          # tokens accepted for a managed local model's context
_TYPE_RE = re.compile(r'^[^\\/:*?"<>|\x00-\x1f]{1,64}$')   # a ComfyUI type name, or a folder's own name
_ENV_NAME_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")
_URL_RE = re.compile(r"^https?://[^\s/]+", re.I)


def defaults():
    return {
        "schema": SCHEMA,
        "setup_done": False,
        "language": "",
        # the page's colours: light, dark or as Windows is set, over one of the backgrounds of catalog/looks.json
        # (an empty background is the catalog's default)
        "appearance": {"theme": "system", "background": "", "backdrop": "acrylic"},
        "server": {"host": DEFAULT_HOST, "port": DEFAULT_PORT},
        "remote_access": {"enabled": False, "key": ""},
        # What the wizard was told about ComfyUI, kept so "read the folders again" needs no retyping.
        "comfyui": {"dir": "", "models_dir": ""},
        # One entry per (folder, ComfyUI model type). A folder registered under two types appears twice, as in
        # ComfyUI itself. Order matters within a type: it is ComfyUI's search order.
        "folders": [],
        "civitai": {
            "token_source": "none", "token": "", "env_file": "", "env_var": DEFAULT_ENV_VAR,
            "sites": list(CIVITAI_SITES),
            "request_interval": 2.0,   # seconds between API requests
            "image_interval": 1.0,     # seconds between cover downloads
        },
        # "system" since 2026-10-23: a VPN that sets only the Windows proxy left the program unable to reach civitai
        # while the browser could (a friend's computer, 2026-10-18). Settings saved before keep their own choice.
        "network": {"mode": "system", "proxy": ""},
        "library_dir": "",             # records and covers; empty means <data>/library
        # Files fingerprinted at the same time. Two is a safe middle: SSDs gain (measured on an NVMe drive whose
        # old files read slowly: 1.7 times the throughput), and a hard disk loses little.
        "hashing": {"workers": 2},
        # Reading the authors' notes (reader.py): by the rules, or by a local language model that Model Depot runs
        # itself (managed: llama-server and a GGUF file) or that the user runs (endpoint: an OpenAI-style address).
        "reader": {
            "mode": "rules",
            "managed": {"server": "", "model_file": "", "context": 16384, "args": ""},
            "endpoint": {"url": "", "model": "", "key": ""},
            "install_dir": "",          # where "download and install" puts llama.cpp and the model; empty: <data>/llm
            # Seconds after the last reading before a managed server is stopped. Short: llama.cpp fills the graphics card
            # (10 of 12 GB, measured 2026-10-02) for as long as it runs, and making images needs the card; a reading
            # that comes later waits 20 to 30 seconds for the model to load again, and nobody waits on a reading.
            "idle_stop": 60,
        },
        # Warming up (library.py): after each scan, the civitai pages the library has none of yet and the first
        # `samples` example images of each model are fetched ahead of time, at the background work's pace, so that a
        # model opens at once the first time it is opened. Off until the user turns it on (2026-10-03): it asks civitai
        # about every model in the library.
        "prewarm": {"enabled": False, "samples": 6},
        # Inbox folders (inbox.py): model files dropped into them are sorted into the library once the user confirms.
        # `dirs` are kept; `once` (the setup's own models folder) are dropped when nothing is left to sort in them;
        # `watch` are folders that hold other things too (the browser's downloads): only their own model files count.
        "inbox": {"dirs": [], "once": [], "watch": []},
        # Technical values this computer sets apart from the shipped ones (advanced.py, advanced.json): only the keys
        # it changes, e.g. {"network": {"quick_total": 20}}.
        "advanced": {},
    }


def parse_env_text(text):
    """KEY=VALUE lines of a .env file. Quotes around the value are dropped; `export KEY=...` is accepted."""
    out = {}
    for line in text.splitlines():
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        if s.lower().startswith("export "):
            s = s[7:].lstrip()
        if "=" not in s:
            continue
        key, value = s.split("=", 1)
        key, value = key.strip(), value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
            value = value[1:-1]
        else:
            value = re.split(r"\s+#", value, maxsplit=1)[0].strip()
        if key:
            out[key] = value
    return out


def read_env_var(path, name):
    """(value, problem). problem is None, "file_missing" or "var_missing". The value is never logged by callers."""
    try:
        with open(path, encoding="utf-8-sig") as f:   # utf-8-sig: PowerShell 5.1 writes a BOM
            text = f.read()
    except (OSError, UnicodeDecodeError):
        return "", "file_missing"
    value = parse_env_text(text).get(name, "")
    return (value, None) if value else ("", "var_missing")


def normal_proxy(text):
    """A proxy address as typed; "127.0.0.1:7890", as VPN programs show it, gets its http://."""
    proxy = str(text or "").strip()
    if re.match(r"^[^\s/:]+:\d{1,5}$", proxy):
        proxy = "http://" + proxy
    return proxy


def route_proxy(mode, proxy):
    """The proxy a request takes for a network setting: None for a direct connection."""
    if mode == "proxy":
        return proxy or None
    if mode == "system":
        return netroute.read()["proxy"]
    return None


def _merge(base, extra):
    """Copy of base with extra laid over it; dicts merge, everything else is replaced."""
    out = copy.deepcopy(base)
    for k, v in (extra or {}).items():
        if isinstance(v, dict) and isinstance(out.get(k), dict):
            out[k] = _merge(out[k], v)
        else:
            out[k] = copy.deepcopy(v)
    return out


def _abs_path(value):
    p = os.path.expanduser(os.path.expandvars(str(value or "").strip().strip('"')))
    return os.path.normpath(p) if p else ""


def normalize(raw):
    """(settings, problems). Settings always has every key; problems lists (field, code) for what was wrong."""
    raw = raw if isinstance(raw, dict) else {}
    base = defaults()
    cfg = _merge(base, raw)
    problems = []
    old_net = raw.get("network") if isinstance(raw.get("network"), dict) else {}
    if int(raw.get("schema") or 1) < 2 and old_net.get("mode") == "direct" and not str(old_net.get("proxy") or "").strip():
        # the setup wizard of 0.6 saved "direct" whatever the user did: a VPN that sets only the Windows proxy then
        # left the program unable to reach civitai (a friend's computer, 2026-10-18). With no system proxy set,
        # "system" connects directly all the same.
        cfg["network"] = {"mode": "system", "proxy": ""}
    cfg["schema"] = SCHEMA
    cfg["setup_done"] = bool(cfg.get("setup_done"))

    if cfg.get("language") not in LANGS:
        cfg["language"] = ""

    look = cfg["appearance"] if isinstance(cfg.get("appearance"), dict) else {}
    theme = look.get("theme") if look.get("theme") in THEMES else "system"
    background = str(look.get("background") or "").strip()
    backdrop = look.get("backdrop") if look.get("backdrop") in BACKDROPS else base["appearance"]["backdrop"]
    cfg["appearance"] = {"theme": theme, "background": background if _LOOK_RE.match(background) else "", "backdrop": backdrop}

    server = cfg["server"] if isinstance(cfg.get("server"), dict) else {}
    host = str(server.get("host") or DEFAULT_HOST).strip()
    try:
        port = int(server.get("port") or DEFAULT_PORT)
    except (TypeError, ValueError):
        port = 0
    if not 1 <= port <= 65535:
        problems.append(("server.port", "bad_port"))
        port = DEFAULT_PORT
    cfg["server"] = {"host": host, "port": port}

    remote = cfg["remote_access"] if isinstance(cfg.get("remote_access"), dict) else {}
    cfg["remote_access"] = {"enabled": bool(remote.get("enabled")), "key": str(remote.get("key") or "")}
    if cfg["remote_access"]["enabled"] and len(cfg["remote_access"]["key"]) < 8:
        problems.append(("remote_access.key", "remote_key_short"))

    comfy = cfg["comfyui"] if isinstance(cfg.get("comfyui"), dict) else {}
    cfg["comfyui"] = {"dir": _abs_path(comfy.get("dir")), "models_dir": _abs_path(comfy.get("models_dir"))}

    folders, seen = [], set()
    for item in cfg.get("folders") if isinstance(cfg.get("folders"), list) else []:
        if not isinstance(item, dict):
            continue
        path = _abs_path(item.get("path"))
        ctype = str(item.get("comfy_type") or "").strip()
        if not path or not os.path.isabs(path):
            problems.append(("folders", "folder_not_absolute"))
            continue
        if not _TYPE_RE.match(ctype):
            problems.append(("folders", "folder_type_bad"))
            continue
        key = (os.path.normcase(path), ctype)
        if key in seen:
            continue
        seen.add(key)
        folders.append({"path": path, "comfy_type": ctype, "enabled": item.get("enabled", True) is not False})
    cfg["folders"] = folders

    civ = cfg["civitai"] if isinstance(cfg.get("civitai"), dict) else {}
    source = civ.get("token_source") if civ.get("token_source") in TOKEN_SOURCES else "none"
    env_var = str(civ.get("env_var") or DEFAULT_ENV_VAR).strip()
    if not _ENV_NAME_RE.match(env_var):
        problems.append(("civitai.env_var", "env_var_bad"))
        env_var = DEFAULT_ENV_VAR
    sites = [str(s).strip().rstrip("/") for s in (civ.get("sites") or []) if _URL_RE.match(str(s).strip())]

    def seconds(value, default):
        try:
            return min(60.0, max(0.0, float(value)))
        except (TypeError, ValueError):
            return default

    cfg["civitai"] = {
        "token_source": source,
        "token": str(civ.get("token") or "").strip(),
        "env_file": _abs_path(civ.get("env_file")),
        "env_var": env_var,
        "sites": sites or list(CIVITAI_SITES),
        "request_interval": seconds(civ.get("request_interval"), base["civitai"]["request_interval"]),
        "image_interval": seconds(civ.get("image_interval"), base["civitai"]["image_interval"]),
    }
    if source == "env_file" and not cfg["civitai"]["env_file"]:
        problems.append(("civitai.env_file", "env_file_missing"))

    net = cfg["network"] if isinstance(cfg.get("network"), dict) else {}
    mode = net.get("mode") if net.get("mode") in NETWORK_MODES else "system"
    proxy = normal_proxy(net.get("proxy"))
    if mode == "proxy" and proxy.lower().startswith("socks"):
        problems.append(("network.proxy", "proxy_socks"))     # aiohttp speaks to HTTP proxies only
    elif mode == "proxy" and not _URL_RE.match(proxy):
        problems.append(("network.proxy", "proxy_bad"))
    cfg["network"] = {"mode": mode, "proxy": proxy}

    lib = _abs_path(cfg.get("library_dir"))
    if lib and not os.path.isabs(lib):
        problems.append(("library_dir", "folder_not_absolute"))
        lib = ""
    cfg["library_dir"] = lib

    hashing = cfg["hashing"] if isinstance(cfg.get("hashing"), dict) else {}
    try:
        workers = int(hashing.get("workers") or base["hashing"]["workers"])
    except (TypeError, ValueError):
        workers = base["hashing"]["workers"]
    cfg["hashing"] = {"workers": min(MAX_HASH_WORKERS, max(1, workers))}

    reader = cfg["reader"] if isinstance(cfg.get("reader"), dict) else {}
    mode = reader.get("mode") if reader.get("mode") in READER_MODES else "rules"
    managed = reader.get("managed") if isinstance(reader.get("managed"), dict) else {}
    endpoint = reader.get("endpoint") if isinstance(reader.get("endpoint"), dict) else {}
    try:
        context = min(CONTEXT_RANGE[1], max(CONTEXT_RANGE[0], int(managed.get("context") or base["reader"]["managed"]["context"])))
    except (TypeError, ValueError):
        context = base["reader"]["managed"]["context"]
    try:
        idle_stop = min(3600, max(30, int(reader.get("idle_stop") or base["reader"]["idle_stop"])))
    except (TypeError, ValueError):
        idle_stop = base["reader"]["idle_stop"]
    cfg["reader"] = {
        "mode": mode,
        "managed": {"server": _abs_path(managed.get("server")), "model_file": _abs_path(managed.get("model_file")),
                    "context": context, "args": str(managed.get("args") or "").strip()[:500]},
        "endpoint": {"url": str(endpoint.get("url") or "").strip().rstrip("/"),
                     "model": str(endpoint.get("model") or "").strip()[:200],
                     "key": str(endpoint.get("key") or "").strip()},
        "install_dir": _abs_path(reader.get("install_dir")),
        "idle_stop": idle_stop,
    }
    if mode == "managed":
        if not cfg["reader"]["managed"]["server"] or not os.path.isfile(cfg["reader"]["managed"]["server"]):
            problems.append(("reader.managed.server", "reader_server_missing"))
        if not cfg["reader"]["managed"]["model_file"] or not os.path.isfile(cfg["reader"]["managed"]["model_file"]):
            problems.append(("reader.managed.model_file", "reader_model_missing"))
    if mode == "endpoint" and not _URL_RE.match(cfg["reader"]["endpoint"]["url"]):
        problems.append(("reader.endpoint.url", "reader_url_bad"))

    warm = cfg["prewarm"] if isinstance(cfg.get("prewarm"), dict) else {}
    try:
        samples = min(20, max(0, int(warm.get("samples") if warm.get("samples") is not None else base["prewarm"]["samples"])))
    except (TypeError, ValueError):
        samples = base["prewarm"]["samples"]
    cfg["prewarm"] = {"enabled": warm.get("enabled") is True, "samples": samples}

    inbox = cfg["inbox"] if isinstance(cfg.get("inbox"), dict) else {}

    def folder_list(value):
        out, seen = [], set()
        for item in value if isinstance(value, list) else []:
            path = _abs_path(item)
            if path and os.path.isabs(path) and os.path.normcase(path) not in seen:
                seen.add(os.path.normcase(path))
                out.append(path)
        return out

    cfg["inbox"] = {"dirs": folder_list(inbox.get("dirs")), "once": folder_list(inbox.get("once")),
                    "watch": folder_list(inbox.get("watch"))}

    cfg["advanced"], bad = advanced.clean(raw.get("advanced") if isinstance(raw.get("advanced"), dict) else {})
    problems += bad
    return cfg, problems


class Config:
    def __init__(self, paths):
        self.paths = paths
        self.data = defaults()
        self.exists = False          # is there a settings file at all
        self.load_problem = None     # set when the file was there but could not be read
        advanced.use({})

    @classmethod
    def load(cls, paths):
        """The settings of the file; the defaults where there is none. A file that is there and cannot be read
        (held by another program for longer than _READ_WAITS, or not JSON) leaves the defaults and load_problem: the
        program starts as unconfigured, and the first save keeps that file under another name."""
        self = cls(paths)

        def read():
            with open(paths.config, "rb") as f:
                return f.read()

        try:
            raw = json.loads(patiently(read, paths.config, _READ_WAITS).decode("utf-8-sig"))
        except FileNotFoundError:
            return self
        except (OSError, ValueError) as e:
            self.load_problem = str(e)
            return self
        self.exists = True
        self.data, _problems = normalize(raw)
        advanced.use(self.data["advanced"])
        return self

    def save(self):
        """Write the file whole: a temporary file first, then a rename, so a crash never leaves half a file. A file
        that could not be read when the program started is not written over: it is set aside first, or the save
        fails."""
        os.makedirs(self.paths.root, exist_ok=True)
        tmp = "%s.%s.tmp" % (self.paths.config, uuid.uuid4().hex[:8])
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(self.data, f, ensure_ascii=False, indent=2)
            f.write("\n")
        try:
            if self.load_problem and os.path.exists(self.paths.config):
                aside = self.paths.config + _ASIDE_SUFFIX
                if os.path.exists(aside):
                    aside = "%s.%d%s" % (self.paths.config, time.time(), _ASIDE_SUFFIX)
                patiently(lambda: os.replace(self.paths.config, aside), self.paths.config)
                log.warning("the settings file that could not be read is kept as %s", aside)
            self.load_problem = None
            patiently(lambda: os.replace(tmp, self.paths.config), self.paths.config)
        except OSError:
            try:
                os.remove(tmp)
            except OSError:
                pass
            raise
        self.exists = True

    # ---- reading --------------------------------------------------------------------------------------------------
    @property
    def configured(self):
        return bool(self.exists and self.data.get("setup_done"))

    @property
    def language(self):
        return self.data.get("language") or ""

    @property
    def host(self):
        return self.data["server"]["host"]

    @property
    def port(self):
        return self.data["server"]["port"]

    def folders(self):
        """The folders to scan, in settings order: [{"path", "comfy_type"}]."""
        return [{"path": f["path"], "comfy_type": f["comfy_type"]} for f in self.data["folders"] if f.get("enabled")]

    def library_dir(self):
        return self.data.get("library_dir") or self.paths.default_library

    def civitai_token(self):
        """(token, problem). problem: None, "empty", "file_missing", "var_missing"."""
        civ = self.data["civitai"]
        if civ["token_source"] == "value":
            return (civ["token"], None) if civ["token"] else ("", "empty")
        if civ["token_source"] == "env_file":
            return read_env_var(civ["env_file"], civ["env_var"])
        return "", None

    def proxy(self):
        """The proxy for a request made now (with "system", Windows' current setting), or None."""
        net = self.data["network"]
        return route_proxy(net["mode"], net["proxy"])

    def public(self):
        """The settings as the page may see them: no key values, only whether one is in place."""
        out = copy.deepcopy(self.data)
        token, problem = self.civitai_token()
        out["civitai"].pop("token", None)
        out["civitai"]["has_token"] = bool(token)
        out["civitai"]["token_problem"] = problem
        out["remote_access"] = {"enabled": self.data["remote_access"]["enabled"],
                                "has_key": bool(self.data["remote_access"]["key"])}
        out["reader"]["endpoint"].pop("key", None)
        out["reader"]["endpoint"]["has_key"] = bool(self.data["reader"]["endpoint"]["key"])
        return out

    def reader_install_dir(self):
        return self.data["reader"]["install_dir"] or os.path.join(self.paths.root, "llm")

    # ---- changing -------------------------------------------------------------------------------------------------
    def update(self, changes, scope=None):
        """Lay `changes` over the current settings. Returns the problems found; nothing is kept if there are any.

        Key fields left empty mean "unchanged": the page never receives the stored keys, so it cannot send them back.
        With `scope` (top-level names), only problems in those sections count: the settings page saves one section at a
        time, and a problem in another one (a local model's file moved away since) must not stop it.
        """
        changes = copy.deepcopy(changes) if isinstance(changes, dict) else {}
        civ = changes.get("civitai")
        if isinstance(civ, dict) and not civ.get("token"):
            civ.pop("token", None)
        remote = changes.get("remote_access")
        if isinstance(remote, dict) and not remote.get("key"):
            remote.pop("key", None)
        reader = changes.get("reader")
        endpoint = reader.get("endpoint") if isinstance(reader, dict) else None
        if isinstance(endpoint, dict) and not endpoint.get("key"):
            endpoint.pop("key", None)
        if isinstance(changes.get("advanced"), dict):
            # the advanced settings are replaced whole, so that a key left out goes back to its shipped value
            base = copy.deepcopy(self.data)
            base["advanced"] = {}
        else:
            base = self.data
        merged, problems = normalize(_merge(base, changes))
        if scope is not None:
            problems = [p for p in problems if p[0].split(".")[0] in scope]
        if not problems:
            self.data = merged
            advanced.use(self.data["advanced"])
        return problems
