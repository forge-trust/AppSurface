"""Validate the identity and environment fields shared by both study observations."""

from evidence_ci_artifacts import require


OBSERVATION_SCHEMA = 1
TOOLCHAIN_FIELDS = ("node", "pnpm", "aspire")
DURATION_FIELDS = frozenset({"cleanupMs", "resourceStartupMs", "plannerMs", "manifestMs"})
COMMON_FIELDS = frozenset({
    "schemaVersion", "run", "attempt", "studySha", "head", "base", "arm", "pair", "state",
    "sourceDigest", "policySha256", "planDigest", "claim", "resources", "cacheSeedSha256",
    "runnerImage", "runnerImageVersion", "sdk", "selection", *TOOLCHAIN_FIELDS,
})
PROBE_FIELDS = COMMON_FIELDS | {"qualificationOnly"}
SAMPLE_FIELDS = COMMON_FIELDS | DURATION_FIELDS


def validate_observation(value, definition, *, run_identity, state, pair, arm, warm_seed):
    """Match the common fields against one frozen study arm.

    Pair zero is an untimed probe. Positive pairs are timed samples. The run
    identity is the run ID, attempt, and full workflow commit SHA. Callers check
    the mode-specific field set before validation and compare the plan and
    policy separately. Failures retain the probe and sample reason codes.
    """

    probe = pair == 0

    def check(condition, probe_reason, sample_reason):
        reason = f"qualification-probe-{probe_reason}" if probe else f"sample-{sample_reason}"
        require(condition, reason)

    check(type(value["schemaVersion"]) is int and value["schemaVersion"] == OBSERVATION_SCHEMA,
          "schema-version", "identity")
    check(type(value["pair"]) is int and value["pair"] == pair, "mode", "identity")
    check((value["arm"], value["state"]) == (arm, state), "arm-state", "identity")
    check(type(value["run"]) is int and type(value["attempt"]) is int
          and (value["run"], value["attempt"], value["studySha"]) == run_identity, "attempt", "identity")
    check((value["head"], value["base"]) == (definition["head"], definition["base"]), "revision", "identity")
    check(value["sourceDigest"] == definition["sourceDigest"], "source", "identity")
    check(type(value["resources"]) is int and value["resources"] == 0, "resources", "resources")
    check(value["cacheSeedSha256"] == (warm_seed if state == "warm" else None), "cache-seed", "cache-seed")

    runner = definition["runner"]
    check((value["runnerImage"], value["runnerImageVersion"]) == (runner["image"], runner["build"]),
          "runner", "runner-image-or-sdk")
    check(value["sdk"] == runner["sdk"], "sdk", "runner-image-or-sdk")
    check(
        all(value[name] == (runner[name] if arm == "baseline" else None) for name in TOOLCHAIN_FIELDS),
        f"{arm}-toolchain", f"{arm}-toolchain",
    )
