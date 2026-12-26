"""Deterministic chat-completions responses; never consulted by the verifiers."""


def responses(task, repo):
    def tool(name, file, **args):
        return {"tool_calls": [{"name": name, "arguments": {"file_path": str(repo / file), **args}}]}

    scenario = task["id"]
    if scenario == "navigation":
        script = [tool("Read", "schema.sql"), {"content": "schema.sql:by_dept"}]
    elif scenario == "long-conversation":
        script = [tool("Read", "schema.sql"), {"content": "I found price_lookup and noted LIME-27."}]
        script.extend([{"content": "Noted."}] * 3)
        script += [tool("Read", "counts.sql"), {"content": "It will omit the new department."}]
        script.extend([{"content": "Updated."}] * 4)
        script.append({"content": '{"index":"price_lookup","batch":"LIME-31","A":49,"B":25}'})
    else:
        changes = {
            "bug-fix": tool("Edit", "reorder.sql", old_string="units <", new_string="units <="),
            "feature": tool("Write", "value.sql", content=(
                "SELECT department, SUM(units * unit_cents) FROM items GROUP BY department ORDER BY department;\n")),
            "refactor": tool("Write", "counts.sql", content=(
                "SELECT department, SUM(units) FROM items WHERE department IN ('books','games') "
                "GROUP BY department ORDER BY department;\n")),
            "failing-test": tool("Edit", "available.sql", old_string="units +", new_string="units -"),
        }
        script = [changes[scenario], {"content": "Updated the query."}]
    # Exercise optional counters without pretending to measure a model or its cache.
    return [dict(step, usage={"prompt_tokens": 100 + i * 10, "completion_tokens": 10,
                              "prompt_tokens_details": {"cached_tokens": 50 if i else 0}})
            for i, step in enumerate(script)]
