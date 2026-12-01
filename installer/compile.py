"""Compile the two Windows programs with the C# compiler of Visual Studio's Build Tools, for a computer that has those
but no .NET SDK (the SDK build is `dotnet build desktop\\ModelDepot.csproj -c Release`; both give the same program):

    python installer\\compile.py desktop      the window around the page: desktop\\app\\ModelDepot.exe
    python installer\\compile.py setup        the setup: installer\\setup\\bin\\ModelDepotSetup.exe

    --settings <file>   another build.local.json (the default is the one beside this script)
    --manifest <file>   setup only: the package's manifest.json, carried by the setup (installer\\build.py passes it)

The compiler's path is "csc" in installer\\build.local.json. The setup also carries 7-Zip's standalone program
("sevenzip") and its own page, so that it installs an update in parts with nothing beside it. Both target .NET Framework 4.8, which Windows 10 and 11
have, and reference the framework's own assemblies and the two WebView2 assemblies kept in desktop\\app.
"""
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
DESKTOP = os.path.join(REPO, "desktop")
WEBVIEW = [os.path.join(DESKTOP, "app", n) for n in ("Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll")]
FRAMEWORK = ["System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll", "System.Net.Http.dll",
             "System.Web.Extensions.dll", "Microsoft.CSharp.dll", "System.IO.Compression.dll",
             "System.IO.Compression.FileSystem.dll"]


def settings(path=None):
    with open(path or os.path.join(HERE, "build.local.json"), encoding="utf-8-sig") as f:
        s = json.load(f)
    if not s.get("csc") or not os.path.isfile(s["csc"]):
        sys.exit("build.local.json: csc must name the C# compiler (Build Tools: MSBuild\\Current\\Bin\\Roslyn\\csc.exe)")
    return s


def version():
    """The program's version, from depot/__init__.py: the exes carry the same one."""
    with open(os.path.join(REPO, "depot", "__init__.py"), encoding="utf-8") as f:
        return re.search(r'__version__ = "([^"]+)"', f.read()).group(1)


def compile_exe(csc, sources, out, icon, manifest, resources=(), references=(), title=""):
    """One WinForms exe for .NET Framework 4.8, x64, carrying the program's version."""
    v = version()
    info = os.path.join(tempfile.mkdtemp(), "AssemblyInfo.cs")
    with open(info, "w", encoding="utf-8") as f:
        f.write('[assembly: System.Reflection.AssemblyTitle("%s")]\n[assembly: System.Reflection.AssemblyProduct("Model Depot")]\n'
                '[assembly: System.Reflection.AssemblyVersion("%s.0")]\n[assembly: System.Reflection.AssemblyFileVersion("%s.0")]\n'
                '[assembly: System.Reflection.AssemblyInformationalVersion("%s")]\n' % (title, v, v, v))
    os.makedirs(os.path.dirname(out), exist_ok=True)
    # the manifest's own version follows too
    with open(manifest, encoding="utf-8") as f:
        text = f.read()
    text = re.sub(r'(<assemblyIdentity version=")[0-9.]+(")', r"\g<1>%s.0\g<2>" % v, text, count=1)
    stamped = os.path.join(os.path.dirname(info), "app.manifest")
    with open(stamped, "w", encoding="utf-8") as f:
        f.write(text)
    cmd = [csc, "/nologo", "/target:winexe", "/platform:x64", "/langversion:latest", "/optimize+", "/debug-",
           "/out:" + out, "/win32icon:" + icon, "/win32manifest:" + stamped]
    cmd += ["/r:" + r for r in FRAMEWORK + list(references)]
    cmd += ["/resource:%s,%s" % (path, name) for path, name in resources]
    cmd += list(sources) + [info]
    result = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    shutil.rmtree(os.path.dirname(info), ignore_errors=True)
    if result.returncode == 0:
        print("version %s" % v)
    if result.returncode != 0:
        sys.exit("csc failed:\n" + result.stdout + result.stderr)
    print("built " + out)


def desktop(s):
    # the window's own code and the app-base kernel copied into desktop\kit (kit.lock.json)
    sources = [os.path.join(d, n) for d in (DESKTOP, os.path.join(DESKTOP, "kit")) for n in sorted(os.listdir(d)) if n.endswith(".cs")]
    out = os.path.join(DESKTOP, "app", "ModelDepot.exe")
    compile_exe(s["csc"], sources, out, os.path.join(DESKTOP, "ModelDepot.ico"), os.path.join(DESKTOP, "app.manifest"),
                resources=[(os.path.join(DESKTOP, "ModelDepot.ico"), "ModelDepot.ico")], references=WEBVIEW,
                title="Model Depot")
    shutil.copyfile(os.path.join(DESKTOP, "App.config"), out + ".config")


def setup_page(zip_path):
    """The setup's page as one zip: installer\\setup\\ui with Model Depot's own style sheet and fonts, as build.py stages it."""
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        ui = os.path.join(HERE, "setup", "ui")
        for name in sorted(os.listdir(ui)):
            z.write(os.path.join(ui, name), name)
        z.write(os.path.join(REPO, "web", "app.css"), "app.css")
        fonts = os.path.join(REPO, "web", "fonts")
        for name in sorted(os.listdir(fonts)):
            z.write(os.path.join(fonts, name), "fonts/" + name)


def setup(s, manifest=None):
    src = os.path.join(HERE, "setup")
    sources = sorted(os.path.join(src, n) for n in os.listdir(src) if n.endswith(".cs"))
    if not s.get("sevenzip") or not os.path.isfile(s["sevenzip"]):
        sys.exit("build.local.json: sevenzip must name 7-Zip's standalone 7za.exe")
    work = tempfile.mkdtemp()
    page = os.path.join(work, "ui.zip")
    setup_page(page)
    # the two WebView2 assemblies and the native loader travel inside the exe (Program.cs unpacks them), and what an
    # update in parts needs without the package beside it (Engine.cs): 7-Zip, the page and the manifest
    resources = [(os.path.join(DESKTOP, "ModelDepot.ico"), "ModelDepot.ico")]
    resources += [(p, os.path.basename(p)) for p in WEBVIEW + [os.path.join(DESKTOP, "app", "WebView2Loader.dll")]]
    resources += [(s["sevenzip"], "7za.exe"), (page, "ui.zip")]
    if manifest:
        resources.append((manifest, "manifest.json"))
    try:
        compile_exe(s["csc"], sources, os.path.join(src, "bin", "ModelDepotSetup.exe"), os.path.join(DESKTOP, "ModelDepot.ico"),
                    os.path.join(src, "app.manifest"), resources=resources, references=WEBVIEW, title="Model Depot Setup")
    finally:
        shutil.rmtree(work, ignore_errors=True)


def main(argv):
    args, options = [], {}
    i = 0
    while i < len(argv):
        if argv[i] in ("--settings", "--manifest") and i + 1 < len(argv):
            options[argv[i][2:]] = argv[i + 1]
            i += 2
        else:
            args.append(argv[i])
            i += 1
    if len(args) != 1 or args[0] not in ("desktop", "setup") or ("manifest" in options and args[0] != "setup"):
        sys.exit(__doc__)
    s = settings(options.get("settings"))
    if args[0] == "desktop":
        desktop(s)
    else:
        setup(s, options.get("manifest"))


if __name__ == "__main__":
    main(sys.argv[1:])
