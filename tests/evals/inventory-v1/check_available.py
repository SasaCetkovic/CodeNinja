"""Run from the inventory project root: python3 check_available.py."""
from pathlib import Path
import sqlite3

with sqlite3.connect(":memory:") as db:
    db.executescript(Path("schema.sql").read_text())
    db.execute("INSERT INTO items VALUES ('B', 'books', 10, 4, 3, 500)")
    rows = db.execute(Path("available.sql").read_text()).fetchall()
    assert rows == [("B", 6)], rows
