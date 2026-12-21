#!/usr/bin/env python3
"""Regenerates Assets/icon.png + Assets/AnyInk.ico for AnyInk.

Delegates to make_logo.py, the single source of truth for the
current shape-only logo. This script used to draw the old
indigo/teal page-and-nib motif itself, so running it silently
reverted the approved logo; it must never draw its own icon
again. Run: python3 tools/make_icon.py
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_logo

if __name__ == "__main__":
    make_logo.main()
