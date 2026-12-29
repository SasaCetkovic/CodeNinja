; CodeNinja-authored HTML tags.

; Void elements can absorb following whitespace or text. Capture just their
; tag, using the void list from the pinned grammar's src/tag.h.
((_ (tag_name) @_tag
  (attribute
    (attribute_name) @_attribute
    [(attribute_value) @name (quoted_attribute_value (attribute_value) @name)])) @definition.id
  (#match? @_attribute "^[Ii][Dd]$")
  (#match? @_tag "(?i)^(area|base|basefont|bgsound|br|col|command|embed|frame|hr|image|img|input|isindex|keygen|link|menuitem|meta|nextid|param|source|track|wbr)$")
  (#not-match? @name "\\s"))

; Keep the whole element for all other IDs, even without an explicit end tag.
((_ . (_ (tag_name) @_tag
  (attribute
    (attribute_name) @_attribute
    [(attribute_value) @name (quoted_attribute_value (attribute_value) @name)]))) @definition.id
  (#match? @_attribute "^[Ii][Dd]$")
  (#not-match? @_tag "(?i)^(area|base|basefont|bgsound|br|col|command|embed|frame|hr|image|img|input|isindex|keygen|link|menuitem|meta|nextid|param|source|track|wbr)$")
  (#not-match? @name "\\s"))

; A heading must be one line of plain text, not fragments around inline markup.
((element
  (start_tag (tag_name) @_tag) .
  (text) @name .
  (end_tag)) @definition.heading
  (#match? @_tag "^[Hh][1-6]$")
  (#not-match? @name "[\\r\\n]"))
