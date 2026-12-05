"""Helpers for exercising scripts embedded in workflow steps."""


def workflow_step_script(source: str, name: str) -> str:
    """Read the literal run block of a named workflow step."""
    start = source.index(f"      - name: {name}\n")
    end = source.find("\n      - name:", start + 1)
    step = source[start : end if end >= 0 else len(source)]
    body = step.split("        run: |\n", 1)[1]
    return "\n".join(
        line[10:] if line.startswith("          ") else ""
        for line in body.splitlines()
        if not line or line.startswith("          ")
    )
