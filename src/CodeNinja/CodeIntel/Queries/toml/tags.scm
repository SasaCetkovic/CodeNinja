; CodeNinja-authored for tree-sitter-toml.
; Match direct children so dotted keys stay intact, including quoted segments.
[
  (table [(bare_key) (quoted_key) (dotted_key)] @name)
  (table_array_element [(bare_key) (quoted_key) (dotted_key)] @name)
] @definition.table

(pair [(bare_key) (quoted_key) (dotted_key)] @name) @definition.key
