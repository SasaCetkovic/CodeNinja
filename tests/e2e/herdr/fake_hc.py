#!/usr/bin/env python3
"""Installed as hc in the offline test's private PATH. Only accept the panel's label announcement."""
import os
from pathlib import Path
import re
import sys


if __name__ == "__main__":
    if "OSC7577_TOKEN" in os.environ:
        sys.exit("resume token inherited by hc")
    if len(sys.argv) != 4 or sys.argv[1:3] != ["label", "t7"] or not re.fullmatch(r"codeninja\.bridge=[0-9a-f]{32}", sys.argv[3]):
        sys.exit("unexpected hc call")
    with Path(os.environ["CN_HC_LABEL"]).open("x", encoding="ascii") as label:
        label.write(sys.argv[3].split("=")[1])
