"""Validate the frozen study definition before emitting runner inputs."""

import json
from pathlib import Path
import sys


scripts = Path(__file__).resolve().parents[2] / "scripts"
sys.path.insert(0, str(scripts))
from evidence_ci_artifacts import require
from evidence_ordinary_reference import read_study_baseline_proof
from evidence_study_job_steps import parse_job_steps
from evidence_study_replay import require_study_replay
from evidence_study_schedule import parse_schedule


def main():
    definition_path = Path(sys.argv[1])
    definition = json.loads(definition_path.read_bytes())
    schedule = parse_schedule(definition)
    parse_job_steps(definition.get("jobSteps"))
    fixture = definition.get("head")
    runner = definition.get("runner")
    tools = ("sdk", "node", "pnpm", "aspire")
    require(
        isinstance(fixture, str)
        and isinstance(runner, dict)
        and all(isinstance(runner.get(tool), str) for tool in tools),
        "study toolchain definition is incomplete",
    )
    read_study_baseline_proof(definition_path, definition)
    workflow_path = scripts.parent / "workflows/evidence-profile-replay.yml"
    require_study_replay(definition_path, definition, workflow_path)
    print(f"fixture={fixture}")
    for tool in tools:
        print(f"{tool}={runner[tool]}")
    print(f"states={json.dumps(schedule.states, separators=(',', ':'))}")


if __name__ == "__main__":
    main()
