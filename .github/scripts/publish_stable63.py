"""Promote the tested 6.3 launcher to the v1.0.0 stable Release."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import zipfile


REPO = "OIRANGEISHA/Nioh-HinoEnma"
TAG = "v1.0.0"
TITLE = "飞缘魔 1.0.0 正式版"
TESTED_SHA = "577bc3e715c2d62b32def46176e3df0d3deb88143a281e220d3f5e84ae7f8c48"
ROOT = Path(__file__).resolve().parents[2]
NOTES = ROOT / "docs/releases/1.0.0.md"
CANDIDATE = "Nioh-HinoEnma-1.0.0-beta.6.3-windows-x64.exe"
TESTED = ROOT / ".github/release-inputs" / CANDIDATE
REBUILT = ROOT / "releases/6.3/build/Release" / CANDIDATE
OUT = ROOT / "artifacts/stable-1.0.0"
EXE = OUT / "Nioh-HinoEnma-1.0.0-windows-x64.exe"
SOURCE = OUT / "Nioh-HinoEnma-1.0.0-source.zip"
API = "repos/" + REPO


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def command(*args):
    return subprocess.check_output(args, cwd=ROOT)


def checksum(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def api(endpoint, *args):
    return json.loads(command("gh", "api", API + endpoint, *args))


def exact_commit():
    commit = command("git", "rev-parse", "HEAD").decode().strip()
    require(re.fullmatch("[0-9a-f]{40}", commit) and commit == os.environ["GITHUB_SHA"],
            "Release checkout is not the requested commit")
    return commit


def prepare(commit):
    require(checksum(TESTED) == TESTED_SHA, "Shipping executable differs from the tested build")
    OUT.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(TESTED, EXE)
    for option in ("self-test", "export-payloads", "export-legacy-payloads"):
        reports = []
        for binary in (EXE, REBUILT):
            report = OUT / (binary.stem + "-" + option + ".json")
            subprocess.run([str(binary), "--" + option, str(report)], cwd=ROOT, check=True)
            reports.append(json.loads(report.read_text("utf-8-sig")))
        if option == "self-test":
            for result in reports:
                require(result["success"] and result["count"] >= 31 and not result["game_access"],
                        "Launcher offline self-tests failed")
        else:
            require(reports[0] == reports[1], "Rebuilt and shipping launcher differ: " + option)

    command("git", "archive", "--format=zip", "--output=" + str(SOURCE), commit)
    with zipfile.ZipFile(SOURCE) as archive:
        names = set(archive.namelist())
        require(archive.comment == commit.encode() and archive.testzip() is None, "Invalid source ZIP")
        require({"releases/6.3/build.ps1", "releases/6.3/launcher/WingAssets.cs",
                 "releases/6.3/data/wing63.bin.gz", "docs/releases/1.0.0.md"} <= names,
                "Source ZIP lacks build inputs or notes")
        require(not any(n.lower().endswith(".exe") for n in names), "Source ZIP includes an executable")
    print("Verified EXE and source:", checksum(EXE), checksum(SOURCE))


def releases():
    pages = api("/releases?per_page=100", "--paginate", "--slurp")
    return [release for page in pages for release in page if release["tag_name"] == TAG]


def check_release(release, commit):
    require(release["tag_name"] == TAG and release["name"] == TITLE
            and release["target_commitish"] == commit
            and not release["prerelease"] and release["body"].replace("\r\n", "\n").strip()
            == NOTES.read_text("utf-8").strip(), "Existing release has different metadata")


def check_tag(commit):
    ref = api("/git/ref/tags/" + TAG)["object"]
    require(ref["type"] == "commit" and ref["sha"] == commit, "Tag points to different source")


def verify_assets(release, assets, *, allow_missing=False):
    remote = release["assets"]
    names = {entry["name"] for entry in remote}
    require(len(remote) == len(names) and names <= assets.keys(), "Unexpected release assets")
    require(allow_missing or names == assets.keys(), "Incomplete release assets")
    for entry in remote:
        file = assets[entry["name"]]
        require(entry["state"] == "uploaded" and entry["size"] == file.stat().st_size,
                "Asset upload is incomplete: " + file.name)
        data = command("gh", "api", API + "/releases/assets/" + str(entry["id"]),
                       "-H", "Accept: application/octet-stream")
        require(hashlib.sha256(data).hexdigest() == checksum(file),
                "Downloaded asset differs: " + file.name)
    return names


def publish(commit):
    require(os.environ["GITHUB_REPOSITORY"] == REPO and os.environ["GITHUB_REF"] == "refs/heads/main",
            "Unexpected publication repository or branch")
    require(checksum(EXE) == TESTED_SHA, "Prepared executable differs from the tested build")
    assets = {path.name: path for path in (EXE, SOURCE)}
    found = releases()
    require(len(found) <= 1, "Duplicate releases for stable tag")
    if found:
        check_release(found[0], commit)
    if not found or found[0]["draft"]:
        require(api("/git/ref/heads/main")["object"]["sha"] == commit, "main advanced before publishing")
    refs = api("/git/matching-refs/tags/" + TAG)
    if not any(ref["ref"] == "refs/tags/" + TAG for ref in refs):
        require(not found, "Existing release lost its tag")
        api("/git/refs", "--method", "POST", "-f", "ref=refs/tags/" + TAG, "-f", "sha=" + commit)
    check_tag(commit)
    if not found:
        command("gh", "release", "create", TAG, "--repo", REPO, "--draft", "--verify-tag",
                "--target", commit, "--title", TITLE, "--notes-file", str(NOTES))
        found = releases()
        require(len(found) == 1 and found[0]["draft"], "New draft could not be read")

    release = found[0]
    endpoint = "/releases/" + str(release["id"])
    check_release(release, commit)
    if release["draft"]:
        present = verify_assets(release, assets, allow_missing=True)
        for name in sorted(assets.keys() - present):
            command("gh", "release", "upload", TAG, str(assets[name]), "--repo", REPO)
        draft = api(endpoint)
        check_release(draft, commit)
        require(draft["draft"], "Draft changed during upload")
        verify_assets(draft, assets)
        require(api("/git/ref/heads/main")["object"]["sha"] == commit, "main advanced during upload")
        check_tag(commit)
        api(endpoint, "--method", "PATCH", "-F", "draft=false", "-F", "prerelease=false",
            "-f", "make_latest=true")
    final = api(endpoint)
    check_release(final, commit)
    verify_assets(final, assets)
    check_tag(commit)
    require(not final["draft"] and api("/releases/latest")["id"] == final["id"],
            "Stable release is not the latest release")
    print("Verified stable release:", final["html_url"])


if __name__ == "__main__":
    {"prepare": prepare, "publish": publish}[sys.argv[1]](exact_commit())
