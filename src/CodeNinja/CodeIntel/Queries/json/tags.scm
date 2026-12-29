; CodeNinja-authored JSON tags.

; Only direct keys of a root object. Both anchors require one complete name,
; never a fragment on either side of an escape sequence.
((document
  (object
    (pair key: (string . (string_content) @name .)) @definition.key))
  (#match? @name "\\S"))
