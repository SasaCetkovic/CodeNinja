; CodeNinja-authored additions to the pinned C++ tags query.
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

(alias_declaration name: (type_identifier) @name) @definition.type
(concept_definition name: (identifier) @name) @definition.concept
(namespace_definition name: (_) @name) @definition.namespace
(namespace_alias_definition name: (namespace_identifier) @name) @definition.namespace

; Match the upstream function_declarator range so SymbolIndex can prefer method.
; Member templates add a declaration wrapper. Pointer and reference returns
; wrap the function too, but reference_declarator has no declarator field.
(field_declaration_list [
  (_ declarator: [
    (function_declarator declarator: [(identifier) (operator_name)] @name) @definition.method
    (_ (function_declarator declarator: [(identifier) (operator_name)] @name) @definition.method)
  ])
  (template_declaration
    (_ declarator: [
      (function_declarator declarator: [(identifier) (operator_name)] @name) @definition.method
      (_ (function_declarator declarator: [(identifier) (operator_name)] @name) @definition.method)
    ]))
])

; Tree-sitter queries cannot recurse. Follow only name fields through up to
; five scopes; qualified_identifier and template_function both use name.
(function_declarator declarator: [
  (field_identifier) @name
  (destructor_name) @name
  (qualified_identifier scope: (template_type) name: (identifier) @name)
  (qualified_identifier name: [
    (destructor_name) @name (operator_name) @name
    (_ name: [
      (identifier) @name (destructor_name) @name (operator_name) @name
      (_ name: [
        (identifier) @name (destructor_name) @name (operator_name) @name
        (_ name: [
          (identifier) @name (destructor_name) @name (operator_name) @name
          (_ name: [(identifier) (destructor_name) (operator_name)] @name)
        ])
      ])
    ])
  ])
]) @definition.method

(function_declarator declarator: (operator_name) @name) @definition.function

(call_expression function: [
  (identifier) @name
  (field_expression field: (field_identifier) @name)
  (field_expression field: (template_method name: (field_identifier) @name))
  (field_expression field: (dependent_name (template_method name: (field_identifier) @name)))
  (template_function name: (identifier) @name)
  (qualified_identifier name: [
    (identifier) @name
    (_ name: [
      (identifier) @name
      (_ name: [
        (identifier) @name
        (_ name: [
          (identifier) @name
          (_ name: [(identifier) @name (_ name: (identifier) @name)])
        ])
      ])
    ])
  ])
]) @reference.call
