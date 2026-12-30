"""Tests for oracle_check helpers.

Only the oracle-comparison helpers remain under pytest: the
generator unit tests moved to the C# suite (tools/GenTests), and the
source-patch marker test was retired together with the Python
generator (oracle_check.py now remains for manual traits comparison
only; it can no longer re-run the generator, which is C# now).
"""
import oracle_check


def test_allowlisted_movable_rule():
    reason = oracle_check.allowlisted("UsdPrim", "movable", False, True)
    assert reason is not None and "definition difference" in reason
    # the opposite direction fails (not allowlisted)
    assert oracle_check.allowlisted("UsdPrim", "movable", True, False) is None
    # other traits are never allowlisted
    assert oracle_check.allowlisted("UsdPrim", "copyable", False, True) is None
    assert oracle_check.allowlisted("UsdPrim", "abstract", True, False) is None


def test_compare_traits_split():
    rows = {"A": {"abstract": False, "default_ctor": True,
                  "copyable": True, "movable": False},
            "B": {"abstract": False, "default_ctor": True,
                  "copyable": False, "movable": True}}
    oracle = {"A": {"abstract": False, "default_ctor": True,
                    "copyable": True, "movable": True},
              "B": {"abstract": False, "default_ctor": True,
                    "copyable": True, "movable": True}}
    failures, allowed = oracle_check.compare_traits(rows, oracle, ["A", "B"])
    assert len(allowed) == 1 and allowed[0]["class"] == "A"
    assert allowed[0]["trait"] == "movable" and "reason" in allowed[0]
    assert len(failures) == 1 and failures[0]["class"] == "B"
    assert failures[0]["trait"] == "copyable"
