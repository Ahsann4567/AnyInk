#!/usr/bin/env python3
"""Logo generation is a separate process now.

The user-chosen Emerald logo ships as exact kit files; never redraw
or recreate it here (that would silently revert the approved logo).
Install/update it with:
  python3 tools/logo/install_emerald_logo.py <AnyInk_Emerald_Logo_Kit.zip>
"""
import os, sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "logo"))

def main():
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    import install_emerald_logo
    install_emerald_logo.main()

if __name__ == "__main__":
    main()
