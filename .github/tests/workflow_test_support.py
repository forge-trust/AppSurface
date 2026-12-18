"""Helpers for exercising scripts embedded in workflow steps."""


def workflow_step_script(source: str, name: str) -> str:
    """Read the literal run block of a named workflow step."""
    lines = source.splitlines()
    matches = [index for index, line in enumerate(lines) if line == f"      - name: {name}"]
    if len(matches) != 1:
        raise ValueError(f"Expected one workflow step named {name!r}, found {len(matches)}")

    # A step ends at any sibling (including unnamed steps) or at the next job.
    step = []
    for line in lines[matches[0] + 1:]:
        if line.strip() and not line.startswith("        "):
            break
        step.append(line)
    runs = [index for index, line in enumerate(step) if line == "        run: |"]
    if len(runs) != 1:
        raise ValueError(f"Expected one literal run block in workflow step {name!r}, found {len(runs)}")

    body = []
    for line in step[runs[0] + 1:]:
        if line.strip() and not line.startswith("          "):
            break
        body.append(line[10:] if line.startswith("          ") else "")
    if not any(line.strip() for line in body):
        raise ValueError(f"Empty literal run block in workflow step {name!r}")
    return "\n".join(body).rstrip("\n")
