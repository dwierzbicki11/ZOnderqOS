#!/usr/bin/env python3
"""Opt-in native x64 AP bootstrap/park overlay for exact Cosmos 3.0.95."""
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parent
raise SystemExit(subprocess.run([
    sys.executable, str(ROOT / "port-cosmos-3095-native.py"),
    *sys.argv[1:2], "--stage", "4", *sys.argv[2:],
], check=False).returncode)
