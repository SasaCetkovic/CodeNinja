; CodeNinja-authored additions to the pinned C tags query.
; Requiring a replacement value skips empty header guards.
(preproc_def name: (identifier) @name value: (preproc_arg)) @definition.macro
(preproc_function_def name: (identifier) @name) @definition.macro

; Upstream handles unions declared with a variable, but not standalone unions.
((union_specifier name: (type_identifier) @name body: (_)) @definition.class . (comment)* . ";")

; Follow declarators, not parameter or return types. A callback can be an
; array element, and a pointer return wraps the whole function declarator.
(type_definition
  declarator: [
    (_ declarator: [(type_identifier) @name (_ declarator: (type_identifier) @name)])
    (function_declarator declarator: (parenthesized_declarator
      (pointer_declarator declarator: [(type_identifier) @name (_ declarator: (type_identifier) @name)])))
    (pointer_declarator declarator: (function_declarator declarator: (parenthesized_declarator
      (pointer_declarator declarator: [(type_identifier) @name (_ declarator: (type_identifier) @name)]))))
  ]) @definition.type

(call_expression function: [
  (identifier) @name
  (field_expression field: (field_identifier) @name)
]) @reference.call
