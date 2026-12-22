"""Install a user-provided DataV GeoJSON locally after checking its exact version."""
import argparse
import hashlib
import os
from pathlib import Path
import tempfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("source", type=Path, help="path to your local 100000_full.json")
data = parser.parse_args().source.read_bytes()
if hashlib.sha256(data).hexdigest() != "99adfeded5223848bbe37a0a12f8023e11ee12161c7800521c27db42fdeac275":
    raise SystemExit("Unknown map version. No files were changed. Keep the built-in tiles or verify the new source first.")
target = Path(__file__).resolve().parents[1] / "wwwroot" / "china.json"
if target.exists():
    raise SystemExit("A map is already installed. No files were changed.")
with tempfile.NamedTemporaryFile(dir=target.parent, prefix="china.json.") as f:
    f.write(data)
    f.flush()
    os.link(f.name, target)
print("Local map installed. Rebuild the application before using it.")
