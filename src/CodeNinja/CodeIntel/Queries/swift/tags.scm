; CodeNinja-authored for tree-sitter-swift. The pinned grammar has no call nodes.
(
  [
    ; In `class Box: Runnable` the grammar groups `Box:` into an ERROR.
    ; Anchor the name to the keyword so we never index Runnable as the class.
    (class_declaration "class" . (comment)* .
      [(identifier) @name (ERROR . (identifier) @name ":")]) @definition.class
    (struct_declaration "struct" . (comment)* .
      [(identifier) @name (ERROR . (identifier) @name ":")]) @definition.struct
    (enum_declaration "enum" . (comment)* .
      [(identifier) @name (ERROR . (identifier) @name ":")]) @definition.enum
    (protocol_declaration "protocol" . (comment)* .
      [(identifier) @name (ERROR . (identifier) @name ":")]) @definition.protocol

    (case_declaration (identifier) @name) @definition.case
    (typealias_declaration (identifier) @name) @definition.type
    (associatedtype_declaration (identifier) @name) @definition.type
    (protocol_typealias_declaration (identifier) @name) @definition.type
    (protocol_method_declaration name: (identifier) @name) @definition.method
    (protocol_variable_declaration (identifier) @name) @definition.property

    (program (function_declaration name: (identifier) @name) @definition.function)
    (build_configuration_statement (function_declaration name: (identifier) @name) @definition.function)

    ; Members are direct children of the type, unlike function-local bindings.
    (_ ["class" "struct" "enum" "extension"]
      [
        (function_declaration name: (identifier) @name) @definition.method
        (constant_declaration name: (identifier) @name) @definition.property
        (variable_declaration name: (identifier) @name) @definition.property
      ])
  ]
  ; Exclude missing names inserted by error recovery.
  (#match? @name "\\S")
)
