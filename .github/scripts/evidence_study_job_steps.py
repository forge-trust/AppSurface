"""Parse the reviewed GitHub Actions step contract for Issue #780."""

from dataclasses import dataclass

from evidence_ci_artifacts import require
from evidence_study_schedule import ARMS, STATES


CONDITION_PARTICIPATION = {
    None: "always",
    "inputs.state == 'warm'": "warm",
    "steps.plan.outputs.packages == 'true'": "baseline",
    "inputs.pair != 0": "timed",
    "inputs.pair == 0": "untimed",
}
JOB_STEP_FIELDS = {
    "runnerLabel",
    "workflowSteps",
    "providerPrefix",
    "postSteps",
    "candidateOptionalPosts",
    "evidenceStep",
}


@dataclass(frozen=True)
class StudyJobSteps:
    runner_label: str
    workflow_names: tuple[str, ...]
    prefix_names: tuple[str, ...]
    post_names: tuple[str, ...]
    candidate_optional_posts: tuple[str, ...]
    evidence_step: str
    _participations: tuple[str, ...]

    def expected_conclusions(self, state, arm, *, timed):
        """Return the ordered conclusions for one timed sample or untimed probe."""

        require(isinstance(state, str) and state in STATES, "study-job-step-state")
        require(isinstance(arm, str) and arm in ARMS, "study-job-step-arm")
        participation_is_active = {
            "always": True,
            "warm": state == "warm",
            "baseline": arm == "baseline",
            "timed": timed,
            "untimed": not timed,
        }
        return [
            "success" if participation_is_active[participation] else "skipped"
            for participation in self._participations
        ]


def _strings(value, reason):
    require(isinstance(value, list), reason)
    require(all(isinstance(item, str) and item for item in value), reason)
    require(len(value) == len(set(value)), reason)
    return tuple(value)


def parse_job_steps(value):
    """Validate and parse the reviewed job-step inventory and provider steps."""

    require(isinstance(value, dict) and set(value) == JOB_STEP_FIELDS, "study-job-steps-shape")

    runner_label = value["runnerLabel"]
    require(
        isinstance(runner_label, str) and runner_label and runner_label.strip() == runner_label,
        "study-job-runner-label",
    )
    workflow_steps = value.get("workflowSteps")
    require(isinstance(workflow_steps, list) and workflow_steps, "study-job-workflow-steps")
    names = []
    participations = []
    for step in workflow_steps:
        require(
            isinstance(step, dict) and set(step) == {"name", "if"},
            "study-job-workflow-step-shape",
        )
        name = step["name"]
        condition = step["if"]
        require(isinstance(name, str) and name, "study-job-workflow-step-name")
        require(
            (condition is None or isinstance(condition, str)) and condition in CONDITION_PARTICIPATION,
            "study-job-workflow-step-condition",
        )
        names.append(name)
        participations.append(CONDITION_PARTICIPATION[condition])

    workflow_names = tuple(names)
    require(len(workflow_names) == len(set(workflow_names)), "study-job-workflow-step-name")
    require(set(participations) == set(CONDITION_PARTICIPATION.values()), "study-job-workflow-step-participation")

    prefix_names = _strings(value.get("providerPrefix"), "study-job-provider-prefix")
    post_names = _strings(value.get("postSteps"), "study-job-post-steps")
    optional_posts = _strings(value.get("candidateOptionalPosts"), "study-job-candidate-optional-posts")
    require(prefix_names and post_names, "study-job-provider-steps")
    require(set(optional_posts) <= set(post_names), "study-job-candidate-optional-posts")
    require(
        optional_posts == tuple(name for name in post_names if name in set(optional_posts)),
        "study-job-candidate-optional-posts",
    )
    require(
        not (set(workflow_names) & (set(prefix_names) | set(post_names)))
        and not (set(prefix_names) & set(post_names)),
        "study-job-step-name-collision",
    )

    evidence_step = value.get("evidenceStep")
    require(isinstance(evidence_step, str) and evidence_step, "study-job-evidence-step")
    require(evidence_step in workflow_names, "study-job-evidence-step")
    require(participations[workflow_names.index(evidence_step)] == "always", "study-job-evidence-step")

    return StudyJobSteps(
        runner_label,
        workflow_names,
        prefix_names,
        post_names,
        optional_posts,
        evidence_step,
        tuple(participations),
    )
