; Wildcard-root patterns must not interfere with filtering a named definition.
(_) @name @reference.any
((function_definition name: (identifier) @name) @definition.function
  (#not-eq? @name "skip"))
(_) @name @reference.other
