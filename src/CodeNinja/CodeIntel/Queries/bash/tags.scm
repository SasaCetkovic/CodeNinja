; CodeNinja-authored for tree-sitter-bash. Assignments aren't declarations.
(function_definition name: (word) @name) @definition.function

; Only literal command names, not arguments or expansions like "$runner".
(command name: (command_name (word) @name)) @reference.call
