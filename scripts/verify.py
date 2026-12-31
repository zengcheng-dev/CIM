"""Validate CIM's local documentation and run its executable regression suites."""
import argparse
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from urllib.parse import unquote, urlsplit

ROOT = Path(__file__).resolve().parents[1]
LINK = re.compile(r'\]\(([^)\s]+)\)|(?:src|href)="([^"]+)"')
CODE = re.compile(r"^\s*(```|~~~)")


def prose(path):
    """Yield text outside fenced examples, including inline HTML image sources."""
    fence = None
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        match = CODE.match(line)
        if match:
            if fence is None:
                fence = match[1]
            elif fence == match[1]:
                fence = None
        elif fence is None:
            yield number, line


def anchors(document):
    for _, line in prose(document):
        if re.match(r"^#{1,6} ", line):
            heading = line.lstrip("# ").strip().lower()
            yield re.sub(r"[^\w -]", "", heading).replace(" ", "-")


def check_docs(root):
    errors = []
    dev = root / "docs/development.md"
    listed = set()
    documents = {root / "AGENTS.md", root / "README.md", root / "docs/android.md", dev, *(root / "docs").rglob("*.md")}
    for doc in sorted(documents):
        if not doc.is_file():
            errors.append(f"Missing {doc.relative_to(root)}")
            continue
        for number, line in prose(doc):
            for match in LINK.finditer(line):
                address = match[1] or match[2]
                url = urlsplit(address)
                if url.scheme or url.netloc:
                    continue
                target = (doc.parent / unquote(url.path)).resolve() if url.path else doc
                if not target.is_relative_to(root) or not target.exists():
                    errors.append(f"{doc.relative_to(root)}:{number} broken local link {address}")
                elif target.suffix == ".md" and url.fragment and unquote(url.fragment) not in anchors(target):
                    errors.append(f"{doc.relative_to(root)}:{number} missing heading {address}")
                if doc == dev:
                    listed.add(target)

    for folder in ("src", "tests", "tools"):
        for project in (root / folder).glob("*/*.csproj"):
            if project.parent not in listed:
                errors.append(f"Document {project.relative_to(root)} in docs/development.md")
    props = ET.parse(root / "Directory.Build.props")
    version = props.findtext("PropertyGroup/Version")
    framework = props.findtext("PropertyGroup/TargetFramework")
    # An owner rename can break update clients before they reach the signed manifest.
    updater = (root / "src/CIM.Infrastructure/Updates/UpdateClient.cs").read_text(encoding="utf-8-sig")
    release_path = re.search(r'const string ReleasePath = "(/[^/"]+/[^/"]+/releases)"', updater)
    if not release_path:
        errors.append("Missing GitHub release path in UpdateClient")
    else:
        downloads = f"https://github.com{release_path[1]}/download/v{version}"
        home = (root / "README.md").read_text(encoding="utf-8-sig")
        for suffix in ("win-x64-Setup.exe", "linux-x64.deb", "linux-x64.tar.gz", "android.apk"):
            url = f"{downloads}/CIM-{version}-{suffix}"
            if f"]({url})" not in home:
                errors.append(f"README.md missing current package link {url}")
    if dev.is_file() and framework not in dev.read_text(encoding="utf-8-sig"):
        errors.append(f"Document {framework} in docs/development.md")
    # Installation commands also name current artifacts. Ignore historical version mentions in prose.
    for doc in (root / "README.md", dev, root / "docs/android.md", root / "docs/guide.md",
                root / "docs/network-and-data.md"):
        if not doc.is_file():
            continue
        for number, line in enumerate(doc.read_text(encoding="utf-8-sig").splitlines(), 1):
            for value in re.findall(r"CIM-(\d+\.\d+\.\d+)-(?:win-x64-Setup|linux-x64|osx-(?:x64|arm64)|android)\.", line):
                if value != version:
                    errors.append(f"{doc.relative_to(root)}:{number} expected artifact version {version}")
    return errors


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--docs-only", action="store_true", help="Check documentation without invoking dotnet")
    args = parser.parse_args()
    errors = check_docs(ROOT)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print("Verified local documentation links, project list and build versions", flush=True)
    if not args.docs_only:
        subprocess.run(["dotnet", "build", "CIM.sln", "-c", "Release", "-warnaserror"], cwd=ROOT, check=True)
        for project in ("tests/CIM.Tests", "tests/CIM.Mobile.Tests"):
            subprocess.run(["dotnet", "run", "--project", project, "-c", "Release", "--no-build"],
                           cwd=ROOT, check=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
