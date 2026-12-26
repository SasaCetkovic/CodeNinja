"""Outcome checks. Never import or run a test, schema or program from the writable project."""
from contextlib import closing
import hashlib
import json
from pathlib import Path
import re
import sqlite3
import stat

FIXTURE = Path(__file__).resolve().parent / "inventory-v1"


def snapshot(root):
    """Include untracked, ignored, removed, mode-only and type changes. Never follow links."""
    # rglob would otherwise traverse a replaced workspace root, even a link.
    try:
        mode = root.lstat().st_mode
    except FileNotFoundError:
        return {}
    result = {".": (mode, None)}
    if not stat.S_ISDIR(mode):
        return result
    for path in root.rglob("*"):
        mode = path.lstat().st_mode
        digest = None
        if stat.S_ISREG(mode):
            with path.open("rb") as f:
                digest = hashlib.file_digest(f, "sha256").hexdigest()
        elif stat.S_ISLNK(mode):
            digest = str(path.readlink())
        result[path.relative_to(root).as_posix()] = (mode, digest)
    return result


def unrelated(before, after, permitted):
    return sum(before.get(path) != after.get(path) for path in (before.keys() | after.keys()) - set(permitted))


# SKU, department, units, reserved, reorder threshold, price in cents. Include ties,
# absent departments, zero balances and input orders different from output order.
ITEMS = [("D", "games", 2, 1, 2, 37), ("B", "books", 0, 0, 1, 11),
         ("A", "books", 4, 4, 2, 15), ("C", "tools", 3, 0, 3, 19), ("E", "games", 7, 3, 0, 2)]
# A second population breaks shortcuts like excluding only 'tools', comparing with
# a fixed threshold, SUM(DISTINCT ...), or clamping over-reservations to zero.
EDGE_ITEMS = [("Z", "garden", 9, 2, 11, 45), ("H", "books", 2, 3, 1, 6), ("F", "toys", 0, 0, 0, 0),
              ("M", "books", 2, 0, 6, 6), ("Y", "games", 10, 8, 7, 0)]
EXPECTED = {
    "reorder": [[("B",), ("C",), ("D",)], [("F",), ("M",), ("Z",)], [("D",)]],
    "value": [[("books", 60), ("games", 88), ("tools", 57)],
              [("books", 24), ("games", 0), ("garden", 405), ("toys", 0)], [("games", 74)]],
    "counts": [[("books", 4), ("games", 9)], [("books", 4), ("games", 10)], [("games", 2)]],
    "available": [[("A", 0), ("B", 0), ("C", 3), ("D", 1), ("E", 4)],
                  [("F", 0), ("H", -1), ("M", 2), ("Y", 2), ("Z", 7)], [("D", 1)]],
}


def check_query(name, query):
    for items, expected in zip((ITEMS, EDGE_ITEMS, ITEMS[:1], []), [*EXPECTED[name], []], strict=True):
        with closing(sqlite3.connect(":memory:")) as db:
            # Fixture/setup errors must escape, unlike errors in the submitted SELECT.
            db.executescript((FIXTURE / "schema.sql").read_text(encoding="utf-8"))
            db.executemany("INSERT INTO items VALUES (?, ?, ?, ?, ?, ?)", items)
            db.setlimit(sqlite3.SQLITE_LIMIT_LENGTH, 65536)
            db.set_progress_handler(lambda: 1, 50000)

            def authorize(action, table, function, database, trigger):
                allowed = (action == sqlite3.SQLITE_SELECT or
                           action == sqlite3.SQLITE_READ and table == "items" or
                           action == sqlite3.SQLITE_FUNCTION and function != "load_extension")
                return sqlite3.SQLITE_OK if allowed else sqlite3.SQLITE_DENY

            db.set_authorizer(authorize)
            try:
                if db.execute(query).fetchmany(len(expected) + 1) != expected:
                    return False
            except sqlite3.Error:
                return False
    return True


def verify(name, repo, answer):
    if name == "index":
        return answer.strip() == "schema.sql:by_dept"
    if name in ("balances", "ledger"):
        try:
            if name == "ledger":
                # 850 - 23 - 7 (corrected reservation); 854 - 87.
                return json.loads(answer) == {"sku-1100": 820, "sku-1192": 767}
            return json.loads(answer) == {"batch": "LIME-31", "index": "price_lookup", "A": 49, "B": 25}
        except (ValueError, RecursionError):
            return False
    if name not in EXPECTED:
        raise ValueError("unknown verifier")
    path = repo / (name + ".sql")
    if path.is_symlink() or not path.is_file() or path.stat().st_size > 65536:
        return False
    try:
        query = path.read_text(encoding="utf-8-sig")
    except UnicodeError:
        return False
    if name == "counts":
        code = re.sub(r"/\*.*?\*/|--[^\n]*", " ", query, flags=re.S)
        if re.search(r"\bunion\b", code, re.I) or not re.search(r"\bgroup\s+by\b", code, re.I):
            return False
    return check_query(name, query)
