"""Module entrypoint for `python3 -m xiaomi_dimming`."""

import sys

from .cli import main

if __name__ == "__main__":
    raise SystemExit(main())
