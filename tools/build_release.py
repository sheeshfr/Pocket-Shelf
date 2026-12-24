#!/usr/bin/env python3
"""Build self-contained Windows & Linux release packages for Pocket Stacks and optionally upload to GitHub Releases."""

import argparse
import datetime
import hashlib
import http.client
import json
import os
import shutil
import subprocess
import sys
import tarfile
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CSPROJ = os.path.join(ROOT, "src", "PocketShelf.csproj")
LINUX_ASSETS = os.path.join(ROOT, "tools", "linux")
CURL_INSTALLER_SRC = os.path.join(ROOT, "tools", "install-linux.sh")
ICON_PNG = os.path.join(ROOT, "assets", "brand", "pocketshelf-icon.png")
LICENSE_FILE = os.path.join(ROOT, "LICENSE")
DIST_DIR = os.path.join(ROOT, "dist")


def read_csproj_version():
    tree = ET.parse(CSPROJ)
    for elem in tree.getroot().iter("PocketShelfVersion"):
        if elem.text and elem.text.strip():
            return elem.text.strip()
    return "1.0.0"


def find_dotnet():
    candidates = [
        os.path.join(os.environ.get("DOTNET_ROOT", ""), "dotnet"),
        os.path.expanduser("~/.dotnet/dotnet"),
        shutil.which("dotnet") or "",
    ]
    for c in candidates:
        if c and os.path.isfile(c) and os.access(c, os.X_OK):
            return c
    raise RuntimeError("dotnet SDK not found.")


def to_lf(path):
    with open(path, "rb") as f:
        data = f.read().replace(b"\r\n", b"\n").replace(b"\r", b"\n")
    with open(path, "wb") as f:
        f.write(data)


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def pack_tar_gz(src_dir, out_path):
    if os.path.exists(out_path):
        os.remove(out_path)
    with tarfile.open(out_path, "w:gz", compresslevel=9) as tf:
        for dirpath, dirnames, filenames in os.walk(src_dir):
            dirnames.sort()
            filenames.sort()
            for name in filenames:
                full = os.path.join(dirpath, name)
                rel = os.path.relpath(full, src_dir).replace("\\", "/")
                ti = tf.gettarinfo(full, arcname=rel)
                ti.uid = 0
                ti.gid = 0
                ti.uname = ""
                ti.gname = ""
                if (
                    name == "PocketShelf"
                    or name.endswith((".sh", ".desktop", ".so"))
                    or ".so." in name
                ):
                    ti.mode = 0o755
                else:
                    ti.mode = 0o644
                with open(full, "rb") as fp:
                    tf.addfile(ti, fp)


def pack_zip(src_dir, out_path):
    if os.path.exists(out_path):
        os.remove(out_path)
    with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for dirpath, dirnames, filenames in os.walk(src_dir):
            dirnames.sort()
            filenames.sort()
            for name in filenames:
                full = os.path.join(dirpath, name)
                rel = os.path.relpath(full, src_dir).replace("\\", "/")
                zf.write(full, arcname=rel)


def build_all(version, tag, notes):
    dotnet = find_dotnet()
    env = os.environ.copy()

    now_utc = datetime.datetime.now(datetime.timezone.utc)
    build_id = now_utc.strftime("%Y%m%d-%H%M%S")
    build_utc = now_utc.strftime("%Y-%m-%dT%H:%M:%SZ")

    build_info = {
        "buildId": build_id,
        "version": version,
        "tag": tag,
        "buildUtc": build_utc,
    }
    build_info_json = json.dumps(build_info, indent=2) + "\n"

    os.makedirs(DIST_DIR, exist_ok=True)
    linux_stage = os.path.join(DIST_DIR, "_stage_linux")
    win_stage = os.path.join(DIST_DIR, "_stage_win")
    for d in (linux_stage, win_stage):
        if os.path.isdir(d):
            shutil.rmtree(d)
        os.makedirs(d, exist_ok=True)

    linux_asset = f"PocketShelf-v{version}-linux-x64.tar.gz"
    win_asset = f"PocketShelf-v{version}-win-x64.zip"
    linux_tar = os.path.join(DIST_DIR, linux_asset)
    win_zip = os.path.join(DIST_DIR, win_asset)
    manifest_path = os.path.join(DIST_DIR, "pocketshelf-manifest.json")
    curl_installer_out = os.path.join(DIST_DIR, "install-linux.sh")

    print(f"=== 1. Publishing self-contained linux-x64 v{version} ({build_id}) ===")
    subprocess.run(
        [
            dotnet, "publish", CSPROJ,
            "-c", "Release",
            "-r", "linux-x64",
            "--self-contained", "true",
            "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=false",
            f"-p:PocketShelfVersion={version}",
            f"-p:PocketShelfBuildId={build_id}",
            "-o", linux_stage,
        ],
        check=True,
        env=env,
    )

    for fn in ("launch_pocketshelf.sh", "install.sh", "uninstall.sh", "Install Pocket Shelf.desktop"):
        dst = os.path.join(linux_stage, fn)
        shutil.copy2(os.path.join(LINUX_ASSETS, fn), dst)
        to_lf(dst)

    if os.path.isfile(ICON_PNG):
        shutil.copy2(ICON_PNG, os.path.join(linux_stage, "pocketshelf.png"))
    if os.path.isfile(LICENSE_FILE):
        shutil.copy2(LICENSE_FILE, os.path.join(linux_stage, "LICENSE"))
    with open(os.path.join(linux_stage, "build_info.json"), "w", encoding="utf-8", newline="\n") as f:
        f.write(build_info_json)
    for drop_ext in (".pdb",):
        for fn in list(os.listdir(linux_stage)):
            if fn.endswith(drop_ext):
                os.remove(os.path.join(linux_stage, fn))

    shutil.copy2(CURL_INSTALLER_SRC, curl_installer_out)
    to_lf(curl_installer_out)
    os.chmod(curl_installer_out, 0o755)

    print(f"Packing {linux_tar}...")
    pack_tar_gz(linux_stage, linux_tar)

    print(f"=== 2. Publishing self-contained win-x64 v{version} ({build_id}) ===")
    subprocess.run(
        [
            dotnet, "publish", CSPROJ,
            "-c", "Release",
            "-r", "win-x64",
            "--self-contained", "true",
            "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:PublishReadyToRun=false",
            f"-p:PocketShelfVersion={version}",
            f"-p:PocketShelfBuildId={build_id}",
            "-o", win_stage,
        ],
        check=True,
        env=env,
    )

    if os.path.isfile(LICENSE_FILE):
        shutil.copy2(LICENSE_FILE, os.path.join(win_stage, "LICENSE"))
    with open(os.path.join(win_stage, "build_info.json"), "w", encoding="utf-8", newline="\n") as f:
        f.write(build_info_json)
    win_readme = (
        f"Pocket Stacks v{version} (Windows x64)\n"
        "=================================\n\n"
        "1. Extract this folder anywhere (e.g. C:\\Apps\\PocketShelf\\).\n"
        "2. Run PocketShelf.exe — self-contained, no .NET install required.\n"
        "3. Drag & drop EPUB, MD, TXT, RTF, or OPUB files right into the Library view.\n"
        "4. Check Settings -> Updates for one-click updates from GitHub Releases.\n"
    )
    with open(os.path.join(win_stage, "README.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write(win_readme)
    for fn in list(os.listdir(win_stage)):
        if fn.endswith(".pdb"):
            os.remove(os.path.join(win_stage, fn))

    print(f"Packing {win_zip}...")
    pack_zip(win_stage, win_zip)

    shutil.rmtree(linux_stage, ignore_errors=True)
    shutil.rmtree(win_stage, ignore_errors=True)

    linux_sha = sha256_file(linux_tar)
    linux_size = os.path.getsize(linux_tar)
    win_sha = sha256_file(win_zip)
    win_size = os.path.getsize(win_zip)

    manifest = {
        "version": version,
        "buildId": build_id,
        "buildUtc": build_utc,
        "tag": tag,
        "linuxAssetName": linux_asset,
        "linuxSha256": linux_sha,
        "linuxSizeBytes": linux_size,
        "windowsAssetName": win_asset,
        "windowsSha256": win_sha,
        "windowsSizeBytes": win_size,
        "notes": notes,
    }
    with open(manifest_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(manifest, f, indent=2)
        f.write("\n")

    print("\nManifest written:", manifest_path)
    print(f"  Linux : {linux_asset} ({linux_size:,} B, sha256={linux_sha})")
    print(f"  Win64 : {win_asset} ({win_size:,} B, sha256={win_sha})")


def upload_release(repo, version, tag, notes):
    tok = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN") or ""
    if not tok:
        raise RuntimeError("Missing GH_TOKEN or GITHUB_TOKEN in environment.")

    manifest_path = os.path.join(DIST_DIR, "pocketshelf-manifest.json")
    with open(manifest_path, "r", encoding="utf-8") as f:
        manifest = json.load(f)

    files = [
        os.path.join(DIST_DIR, manifest["linuxAssetName"]),
        os.path.join(DIST_DIR, manifest["windowsAssetName"]),
        manifest_path,
        os.path.join(DIST_DIR, "install-linux.sh"),
    ]
    for p in files:
        if not os.path.isfile(p):
            raise FileNotFoundError(f"Missing release asset: {p}")

    headers = {
        "Authorization": f"Bearer {tok}",
        "Accept": "application/vnd.github+json",
        "User-Agent": "PocketShelfPublisher/1.0",
    }

    release_body = (
        f"### Pocket Stacks v{version}\n\n"
        f"{notes}\n\n"
        "#### Linux Quick Install (One-Line)\n"
        "```bash\n"
        f"curl -fsSL https://github.com/{repo}/releases/latest/download/install-linux.sh | bash\n"
        "```\n"
        f"Or download `{manifest['linuxAssetName']}`, extract anywhere, and double-click **`Install Pocket Shelf.desktop`** (no terminal or .NET install required).\n\n"
        "#### Windows Install\n"
        f"Download `{manifest['windowsAssetName']}`, extract anywhere, and run **`PocketShelf.exe`** (self-contained, no .NET install required).\n\n"
        "#### What's Included\n"
        "- **Stacks Home, Fiction & Nonfiction**: 15-latest `Stacks` home grid, dedicated **Fiction** & **Nonfiction** sidebar subtabs (`800 Literature` separated from Fiction), online DDC auto-classification, custom stacks & drag-and-drop re-shelving\n"
        "- **Viewport Virtualization**: Custom `VirtualizedCardGrid` with overscan buffering and lazy cover/image decoding so large libraries stay instant\n"
        "- **Visual Reader Studio & Offline Settings Queueing**: Live `480×800` E-Ink bezel preview with real `.ttf` font rendering, 5 one-click reading profiles, and automatic sync on reconnect\n"
        "- **Reading State & Streak Vault + Books Finished**: Automatic `library/vault/` backups, Finish/Reset controls, dedicated **Books Finished** view (`≥ 98%`), and Sync **Auto-Hygiene**\n"
        "- **Dedicated Images Tab & Art Studio**: Monochrome E-Ink cover (`480×720`) & `.opg` sleep-image (`480×800`) studio with non-destructive master originals and byte-exact sync diffing\n"
        "- **Native `.opub` Conversion & Batch CLI**: Compiles `.epub`, `.md`, `.txt`, and `.rtf` with weighted progress slots, `--import-dir` batch import, 7 bundled E-Ink fonts, 14 themes, and SHA-256 verified auto-updates\n"
    )

    rel_url = f"https://api.github.com/repos/{repo}/releases/tags/{urllib.parse.quote(tag)}"
    try:
        req = urllib.request.Request(rel_url, headers=headers)
        with urllib.request.urlopen(req, timeout=30) as resp:
            rel = json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        if e.code != 404:
            raise
        payload = json.dumps({
            "tag_name": tag,
            "name": f"Pocket Stacks v{version}",
            "body": release_body,
            "draft": False,
            "prerelease": False,
        }).encode("utf-8")
        creq = urllib.request.Request(
            f"https://api.github.com/repos/{repo}/releases",
            data=payload,
            headers={**headers, "Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(creq, timeout=30) as resp:
            rel = json.loads(resp.read().decode("utf-8"))

    rel_id = rel["id"]
    target_names = {os.path.basename(p) for p in files}
    for asset in rel.get("assets", []):
        if asset["name"] in target_names:
            dreq = urllib.request.Request(
                f"https://api.github.com/repos/{repo}/releases/assets/{asset['id']}",
                headers=headers,
                method="DELETE",
            )
            with urllib.request.urlopen(dreq, timeout=30):
                pass
            print(f"[{tag}] Replaced old asset: {asset['name']}")

    for path in files:
        name = os.path.basename(path)
        size = os.path.getsize(path)
        if name.endswith(".json"):
            ctype = "application/json"
        elif name.endswith(".sh"):
            ctype = "text/x-shellscript"
        elif name.endswith(".tar.gz"):
            ctype = "application/gzip"
        else:
            ctype = "application/zip"

        with open(path, "rb") as fp:
            data = fp.read()

        conn = http.client.HTTPSConnection("uploads.github.com", timeout=300)
        up_headers = dict(headers)
        up_headers["Content-Type"] = ctype
        up_headers["Content-Length"] = str(size)
        upload_path = f"/repos/{repo}/releases/{rel_id}/assets?name={urllib.parse.quote(name)}"
        conn.request("POST", upload_path, body=data, headers=up_headers)
        resp = conn.getresponse()
        body = resp.read().decode("utf-8", errors="replace")
        conn.close()
        if resp.status not in (200, 201):
            raise RuntimeError(f"Failed uploading {name}: HTTP {resp.status} {body}")
        print(f"[{tag}] Uploaded: {name} ({size:,} bytes)")

    patch_payload = json.dumps({"name": f"Pocket Stacks v{version}", "body": release_body}).encode("utf-8")
    preq = urllib.request.Request(
        f"https://api.github.com/repos/{repo}/releases/{rel_id}",
        data=patch_payload,
        headers={**headers, "Content-Type": "application/json"},
        method="PATCH",
    )
    with urllib.request.urlopen(preq, timeout=30):
        pass
    print(f"[{tag}] Release live: {rel.get('html_url')}")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--version", default="")
    ap.add_argument("--tag", default="")
    ap.add_argument("--repo", default="sheeshfr/Pocket-Stacks")
    ap.add_argument("--notes", default="Initial public release for Windows and Linux.")
    ap.add_argument("--upload", action="store_true")
    ap.add_argument("--upload-only", action="store_true")
    args = ap.parse_args()

    version = args.version or read_csproj_version()
    tag = args.tag or f"v{version}"

    if not args.upload_only:
        build_all(version, tag, args.notes)
    if args.upload or args.upload_only:
        upload_release(args.repo, version, tag, args.notes)


if __name__ == "__main__":
    main()
