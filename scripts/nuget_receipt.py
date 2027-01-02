"""Bind the signed NuGet.org payload to the offline consumer's exact artifact."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
import xml.etree.ElementTree as ET
import zipfile

LIMIT = 128 * 1024 * 1024


def download(version, destination):
    name = f"tryagi.codex.{version.lower()}.nupkg"
    url = f"https://api.nuget.org/v3-flatcontainer/tryagi.codex/{version.lower()}/{name}"
    # Reserve five of the job's twenty minutes for setup, signature checks and upload.
    deadline = time.monotonic() + 900
    reason = "deadline reached"
    delay = 5
    request = Request(url, headers={"Cache-Control": "no-cache"})
    while (remaining := deadline - time.monotonic()) > 0:
        try:
            with urlopen(request, timeout=min(25, remaining)) as response:
                data = response.read(LIMIT + 1)
                if not data or len(data) > LIMIT:
                    raise ValueError("Unexpected NuGet package size")
                destination.write_bytes(data)
                return url
        except HTTPError as error:
            if error.code not in (404, 408, 429, 500, 502, 503, 504):
                raise
            reason = f"HTTP {error.code}"
            error.close()
        except (URLError, TimeoutError) as error:
            reason = type(error).__name__
        remaining = deadline - time.monotonic()
        if remaining <= 1:
            break
        wait = min(delay, remaining - 1)
        print(f"NuGet {version} unavailable ({reason}), retrying in {wait:.1f}s", flush=True)
        time.sleep(wait)
        delay = min(45, delay * 2)
    raise RuntimeError(f"NuGet {version} unavailable within the indexing window ({reason})")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def payload(path, version, commit):
    with zipfile.ZipFile(path) as archive:
        entries = archive.infolist()
        if len(entries) > 4096 or sum(e.file_size for e in entries) > LIMIT:
            raise ValueError("Unexpected NuGet payload size")
        names = archive.namelist()
        if len({name.casefold() for name in names}) != len(names):
            raise ValueError("Ambiguous package entries")
        spec, = [name for name in names if name.endswith(".nuspec")]
        metadata = ET.fromstring(archive.read(spec)).find("{*}metadata")
        if (metadata is None or metadata.findtext("{*}id") != "tryAGI.Codex"
                or metadata.findtext("{*}version") != version
                or metadata.find("{*}repository") is None
                or metadata.find("{*}repository").get("commit") != commit):
            raise ValueError("Package identity or source mismatch")
        # NuGet.org adds its own repository signature after the upload.
        return {name: digest(archive.read(name)) for name in names if name != ".signature.p7s"}


def main():
    version = os.environ["EXPECTED_VERSION"]
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?", version):
        raise ValueError("Invalid NuGet version")
    commit = os.environ["GITHUB_SHA"]
    root = Path(os.environ["RUNNER_TEMP"])
    local, = (root / "codex-receipt").rglob("tryAGI.Codex.*.nupkg")
    artifact = digest(local.read_bytes())
    if artifact != os.environ["EXPECTED_SHA256"]:
        raise ValueError("Offline consumer artifact mismatch")
    expected = payload(local, version, commit)
    remote = root / f"tryagi.codex.{version.lower()}.nupkg"
    url = download(version, remote)
    subprocess.run(["dotnet", "nuget", "verify", str(remote), "--all"], check=True)
    if payload(remote, version, commit) != expected:
        raise ValueError("Published payload differs from the offline-tested SDK")
    receipt = dict(schemaVersion=1, package="tryAGI.Codex", version=version, commit=commit,
                   source=url, artifactSha256=artifact, publishedSha256=digest(remote.read_bytes()),
                   run=os.environ["GITHUB_RUN_ID"], attempt=os.environ["GITHUB_RUN_ATTEMPT"],
                   signatureVerified=True, entries=expected)
    Path("nuget-receipt.json").write_text(json.dumps(receipt, indent=2, sort_keys=True) + "\n")


if __name__ == "__main__":
    main()
