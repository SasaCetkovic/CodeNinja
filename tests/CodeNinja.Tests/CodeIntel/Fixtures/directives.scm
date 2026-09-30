((function_definition name: (identifier) @name) @definition.function
 (#strip! @name "ignored")
 (#select-adjacent! @name @definition.function)
 (#codeninja-arbitrary! @name))
