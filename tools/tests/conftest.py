"""Pytest fixtures for the generator toolchain tests.

The tests exercise the generator's pure logic only (classification,
traits finalization, emitter fragments, model adapters, oracle
comparison helpers). They do not need an OpenUSD build: importing
gen_fullapi only requires the USD_INC / TBB_INC / CLANG_INC variables
to be non-empty, and the clang Python bindings to be importable
(pip packages `clang` + `libclang`).
"""
import os
import sys

import pytest

TOOLS_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, TOOLS_DIR)

# gen_fullapi sys.exit()s at import when these are unset; the pure
# functions under test never touch the real directories.
os.environ.setdefault("USD_INC", "/nonexistent-usd-inc")
os.environ.setdefault("TBB_INC", "/nonexistent-usd-inc")
os.environ.setdefault("CLANG_INC", "/nonexistent-clang-inc")


@pytest.fixture(autouse=True)
def clean_gen_globals():
    """Isolate tests from gen_fullapi's module-global registries."""
    import gen_fullapi as gen
    saved = (dict(gen.TARGETS), dict(gen.TRAITS), dict(gen.STORAGE),
             dict(gen.DECODE_SPECS), set(gen.HANDLE_SPECS))
    for reg in (gen.TARGETS, gen.TRAITS, gen.STORAGE, gen.DECODE_SPECS,
                gen.HANDLE_SPECS):
        reg.clear()
    yield
    for reg, snap in zip((gen.TARGETS, gen.TRAITS, gen.STORAGE,
                          gen.DECODE_SPECS, gen.HANDLE_SPECS), saved):
        reg.clear()
        reg.update(snap)
