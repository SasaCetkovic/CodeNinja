CREATE TABLE items (
    sku TEXT PRIMARY KEY,
    department TEXT NOT NULL,
    units INTEGER NOT NULL,
    reserved INTEGER NOT NULL,
    reorder_at INTEGER NOT NULL,
    unit_cents INTEGER NOT NULL
);

CREATE INDEX by_dept ON items (department, sku);
CREATE INDEX restock ON items (units, reorder_at);
CREATE INDEX price_lookup ON items (unit_cents);
