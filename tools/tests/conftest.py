"""Pytest setup for the tools tests.

Only the oracle_check helper tests remain here (the generator unit
tests moved to the C# suite in tools/GenTests). The remaining tests
import oracle_check from the tools directory, so make sure it is on
sys.path regardless of the directory pytest is invoked from.
"""
import os
import sys

TOOLS_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, TOOLS_DIR)
