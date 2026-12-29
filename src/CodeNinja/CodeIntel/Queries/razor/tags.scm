; CodeNinja-authored for tree-sitter-razor. The grammar includes C# but
; requires a route string on @page and does not check matching HTML tag names.
(
  [
    (razor_page_directive (string_literal . (string_literal_content) @name .)) @definition.page
    (razor_section (identifier) @name) @definition.section
    (razor_inject_directive
      (variable_declaration (variable_declarator name: (identifier) @name))) @definition.property

    ; @code and @functions have two at_block tokens (@ and the keyword),
    ; unlike @{ ... }. Even members can parse as locals at this level.
    (razor_block "at_block" "at_block"
      [
        (method_declaration name: (identifier) @name) @definition.method
        (local_function_statement name: (identifier) @name) @definition.method
        (field_declaration
          (variable_declaration (variable_declarator name: (identifier) @name))) @definition.field
        (local_declaration_statement
          (variable_declaration (variable_declarator name: (identifier) @name))) @definition.field
      ])

    (declaration_list
      [
        (method_declaration name: (identifier) @name) @definition.method
        (field_declaration
          (variable_declaration (variable_declarator name: (identifier) @name))) @definition.field
      ])
    (property_declaration name: (identifier) @name) @definition.property
    (class_declaration name: (identifier) @name) @definition.class
    (interface_declaration name: (identifier) @name) @definition.interface
    (record_declaration name: (identifier) @name) @definition.record
    (struct_declaration name: (identifier) @name) @definition.struct
    (enum_declaration name: (identifier) @name) @definition.enum
    (delegate_declaration name: (identifier) @name) @definition.delegate
  ]
  ; Skip blank routes and zero-width identifiers inserted during error recovery.
  (#match? @name "\\S")
)

(invocation_expression function: (identifier) @name) @reference.call
(invocation_expression function: (member_access_expression name: (identifier) @name)) @reference.send
