; CodeNinja-authored CSS tags.

; One complete selector per list member. Ignore comments between selectors
; and names that would span multiple lines of the outline.
((rule_set
  (selectors (_) @name)) @definition.selector
  (#not-match? @name "^/|[\\r\\n]"))

(keyframes_statement (keyframes_name) @name) @definition.keyframes
