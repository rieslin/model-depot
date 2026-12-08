"""The companions list (companions.json): the files each base model family needs beside its model, with the official
address, ComfyUI folder and fingerprint. Some go in a sub-folder of their type's folder: the prompt enhancers in
text_encoders\\pe (the folder norm agreed on 2026-10-24), so that ComfyUI's lists tell them from the text encoders.
A file is placed by its fingerprint, or by its exact size before it has one, never by its name."""
import json
import os

from . import families, folders

_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "companions.json")
_table = None


def table():
    global _table
    if _table is None:
        with open(_PATH, encoding="utf-8") as f:
            _table = json.load(f)
    return _table


def known(sha256):
    """True for the fingerprint of a file on the list (an official file, whatever civitai knows of it)."""
    return bool(sha256) and any(row["sha256"] == sha256 for row in table()["files"])


def used_by(sha256):
    """The base-model families the list names for a file, by its fingerprint, in the list's order: several for a file
    they share (Krea 2 and Anima's VAE). Only families of the families catalog ([] for an upscaler of its own)."""
    if not sha256:
        return []
    known = families.table()
    return list(dict.fromkeys(row["family"] for row in table()["files"] if row["sha256"] == sha256 and row["family"] in known))


def match(comfy_type, sha256=None, size=None):
    """The list's row for a file of this ComfyUI type, by its fingerprint or its exact size; None when it is not on the
    list. A fingerprint match wins over a size match."""
    rows = [row for row in table()["files"] if row["directory"] == comfy_type]
    if sha256:
        for row in rows:
            if row["sha256"] == sha256:
                return row
    if size:
        for row in rows:
            if row["bytes"] == size:
                return row
    return None


def subfolder(comfy_type, sha256=None, size=None):
    """The sub-folder a file of this ComfyUI type goes in, by its fingerprint or its exact size; "" when none."""
    for row in table()["files"]:
        if not row.get("subfolder") or row["directory"] != comfy_type:
            continue
        if (sha256 and row["sha256"] == sha256) or (size and row["bytes"] == size):
            return row["subfolder"]
    return ""


def family(comfy_type, sha256=None, size=None):
    """The base-model family the list gives a file of this ComfyUI type ("seedvr2"), by fingerprint or exact size; None
    when it is not on the list."""
    row = match(comfy_type, sha256, size)
    return row["family"] if row else None


def norm_folder(cfg, path):
    """True for a norm sub-folder directly in a settings folder, which may be made on demand: one the list names
    (text_encoders\\pe), or a base model's in a folder of a type placed per base model (diffusion_models\\moss)."""
    path = os.path.normpath(str(path or ""))
    parent = os.path.dirname(path)
    root = folders.owning_root(cfg, parent)
    if not root or os.path.normcase(root["path"]) != os.path.normcase(parent):
        return False
    names = {row["subfolder"].lower() for row in table()["files"] if row.get("subfolder")}
    if set(root.get("comfy_types") or ()) & folders.family_types():
        names |= folders.family_folder_names()
    return os.path.basename(path).lower() in names
