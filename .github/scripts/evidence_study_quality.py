"""Build and verify the reviewed selection-quality evidence for Issue #780."""

from pathlib import PurePosixPath

from evidence_ci_artifacts import InvalidEvidence, require


REVIEW_FIELDS = {
    "case",
    "requiredRisks",
    "allowedPackageChecks",
    "baselinePackageChecks",
    "candidatePackageChecks",
}
QUALITY_FIELDS = {
    "reviews",
    "baselineMissedRisks",
    "candidateMissedRisks",
    "requiredRisks",
    "baselineUnnecessarySelections",
    "baselineSelectedChecks",
    "candidateUnnecessarySelections",
    "candidateSelectedChecks",
    "knownRegression",
    "retainedChecks",
}
COUNT_FIELDS = (
    "baselineMissedRisks",
    "candidateMissedRisks",
    "requiredRisks",
    "baselineUnnecessarySelections",
    "baselineSelectedChecks",
    "candidateUnnecessarySelections",
    "candidateSelectedChecks",
)


def _strings(value, reason, *, allow_empty=True):
    require(isinstance(value, list), reason)
    require(all(isinstance(item, str) and item for item in value), reason)
    require(allow_empty or value, reason)
    require(len(value) == len(set(value)), reason)
    return value


def _definition_quality(definition):
    require(isinstance(definition, dict), "selection-quality-definition")
    cases_definition = definition.get("selectionQuality")
    require(isinstance(cases_definition, dict), "selection-quality-definition")

    cases = cases_definition.get("cases")
    require(isinstance(cases, list) and cases, "selection-quality-cases")
    names = []
    required_risks = set()
    for case in cases:
        required_case_fields = {
            "case", "paths", "requiredRisks", "allowedPackageChecks", "retainedCoverage"
        }
        optional_case_fields = {"expectedProfileId", "expectedRequiresCoverage", "expectedRequiresNativeCoverage"}
        require(
            isinstance(case, dict)
            and required_case_fields <= set(case) <= required_case_fields | optional_case_fields,
            "selection-quality-case-definition",
        )
        name = case.get("case")
        require(isinstance(name, str) and name, "selection-quality-case-name")
        names.append(name)
        paths = _strings(case.get("paths"), "selection-quality-case-paths", allow_empty=False)
        for value in paths:
            path = PurePosixPath(value)
            require(not path.is_absolute() and ".." not in path.parts and "\\" not in value,
                    "selection-quality-case-path")
        risks = _strings(case.get("requiredRisks"), "selection-quality-case-risks")
        required_risks.update(risks)
        _strings(case.get("allowedPackageChecks"), "selection-quality-allowed-checks")
        expected_profile = case.get("expectedProfileId")
        require(expected_profile is None or (isinstance(expected_profile, str) and expected_profile),
                "selection-quality-expected-profile")
        for field in ("expectedRequiresCoverage", "expectedRequiresNativeCoverage"):
            require(field not in case or type(case[field]) is bool, "selection-quality-expected-coverage")
        retained_coverage = case.get("retainedCoverage")
        require(isinstance(retained_coverage, list), "selection-quality-retained-coverage")
        retained_risks = set()
        for retained in retained_coverage:
            require(
                isinstance(retained, dict) and set(retained) == {"risk", "evidence"},
                "selection-quality-retained-coverage",
            )
            risk = retained.get("risk")
            evidence = retained.get("evidence")
            require(risk in risks and risk not in retained_risks, "selection-quality-retained-risk")
            retained_risks.add(risk)
            retained_checks = cases_definition.get("retainedChecks")
            require(isinstance(evidence, str) and isinstance(retained_checks, dict),
                    "selection-quality-retained-evidence")
            evidence_value = retained_checks.get(evidence)
            require(
                (isinstance(evidence_value, bool) and evidence_value)
                or (isinstance(evidence_value, int) and not isinstance(evidence_value, bool) and evidence_value > 0),
                "selection-quality-retained-evidence",
            )
    require(len(names) == len(set(names)), "selection-quality-case-name")

    assertion_families = cases_definition.get("assertionFamilies")
    require(isinstance(assertion_families, dict), "selection-quality-assertion-families")
    for family, risks in assertion_families.items():
        require(isinstance(family, str) and family, "selection-quality-assertion-family")
        coverage = _strings(risks, "selection-quality-assertion-coverage", allow_empty=False)
        require(set(coverage) <= required_risks, "selection-quality-assertion-coverage")

    retained_checks = cases_definition.get("retainedChecks")
    require(isinstance(retained_checks, dict), "selection-quality-retained-checks")
    known_regression = definition.get("knownRegression")
    require(isinstance(known_regression, dict), "selection-quality-known-regression")

    states = definition.get("states")
    require(isinstance(states, list) and states and all(isinstance(state, str) and state for state in states),
            "study-states")
    require(len(states) == len(set(states)), "study-states")
    pair_count = definition.get("pairsPerState")
    minimum_pairs = definition.get("minimumSuccessfulPairsPerState")
    require(isinstance(pair_count, int) and not isinstance(pair_count, bool) and pair_count > 0,
            "study-pair-count")
    require(
        isinstance(minimum_pairs, int) and not isinstance(minimum_pairs, bool)
        and 0 < minimum_pairs <= pair_count,
        "study-minimum-pair-count",
    )
    pair_order = definition.get("pairOrder")
    require(
        isinstance(pair_order, dict) and set(pair_order) == {"odd", "even"}
        and pair_order["odd"] in {"baseline", "candidate"}
        and pair_order["even"] in {"baseline", "candidate"}
        and pair_order["odd"] != pair_order["even"],
        "study-pair-order",
    )
    return cases, assertion_families, retained_checks, known_regression


def _observations_by_case(observations, cases, reason):
    require(isinstance(observations, dict), reason)
    expected_names = [case["case"] for case in cases]
    require(list(observations) == expected_names, reason)
    normalized = {}
    for name in expected_names:
        normalized[name] = _strings(observations[name], reason)
    return normalized


def _totals(reviews, cases, assertion_families, retained_checks):
    cases_by_name = {case["case"]: case for case in cases}
    totals = {
        "baselineMissedRisks": 0,
        "candidateMissedRisks": 0,
        "requiredRisks": 0,
        "baselineUnnecessarySelections": 0,
        "baselineSelectedChecks": 0,
        "candidateUnnecessarySelections": 0,
        "candidateSelectedChecks": 0,
    }
    for review in reviews:
        case = cases_by_name[review["case"]]
        required = set(case["requiredRisks"])
        totals["requiredRisks"] += len(required)
        independently_covered = {
            row["risk"]
            for row in case["retainedCoverage"]
            if retained_checks[row["evidence"]]
        }
        allowed = set(case["allowedPackageChecks"])
        for arm in ("baseline", "candidate"):
            selected = review[f"{arm}PackageChecks"]
            accepted_coverage = set(independently_covered)
            for family in selected:
                if family in allowed:
                    accepted_coverage.update(assertion_families.get(family, []))
            totals[f"{arm}MissedRisks"] += len(required - accepted_coverage)
            totals[f"{arm}UnnecessarySelections"] += sum(family not in allowed for family in selected)
            totals[f"{arm}SelectedChecks"] += len(selected)
    return totals


def _validate_quality(quality, cases, assertion_families, retained_checks, known_regression):
    require(isinstance(quality, dict) and set(quality) == QUALITY_FIELDS, "selection-quality-shape")
    reviews = quality.get("reviews")
    require(isinstance(reviews, list) and len(reviews) == len(cases), "selection-quality-reviews")

    verified_reviews = []
    for case, review in zip(cases, reviews):
        require(isinstance(review, dict) and set(review) == REVIEW_FIELDS, "selection-quality-review-shape")
        require(review.get("case") == case["case"], "selection-quality-review-case")
        required = _strings(review.get("requiredRisks"), "selection-quality-review-risks")
        allowed = _strings(review.get("allowedPackageChecks"), "selection-quality-review-allowed")
        baseline = _strings(review.get("baselinePackageChecks"), "selection-quality-review-baseline")
        candidate = _strings(review.get("candidatePackageChecks"), "selection-quality-review-candidate")
        require(required == case["requiredRisks"], "selection-quality-review-risks")
        require(allowed == case["allowedPackageChecks"], "selection-quality-review-allowed")
        verified_reviews.append({
            "case": case["case"],
            "requiredRisks": required,
            "allowedPackageChecks": allowed,
            "baselinePackageChecks": baseline,
            "candidatePackageChecks": candidate,
        })

    expected_totals = _totals(verified_reviews, cases, assertion_families, retained_checks)
    for field in COUNT_FIELDS:
        value = quality.get(field)
        require(
            isinstance(value, int) and not isinstance(value, bool) and value == expected_totals[field],
            "selection-quality-counts",
        )
    require(quality.get("knownRegression") == known_regression, "selection-quality-known-regression")
    require(quality.get("retainedChecks") == retained_checks, "selection-quality-retained-checks")
    return {"reviews": verified_reviews, **expected_totals,
            "knownRegression": known_regression, "retainedChecks": retained_checks}


def validate_quality(quality, definition):
    """Return canonical quality evidence after checking it against the review definition."""

    definition_parts = _definition_quality(definition)
    return _validate_quality(quality, *definition_parts)


def build_quality(definition, baseline_observations, candidate_observations):
    """Build reviewed counts from per-case producer IDs observed from the package planner."""

    cases, assertion_families, retained_checks, known_regression = _definition_quality(definition)
    baseline = _observations_by_case(baseline_observations, cases, "selection-quality-baseline-observations")
    candidate = _observations_by_case(candidate_observations, cases, "selection-quality-candidate-observations")
    reviews = [
        {
            "case": case["case"],
            "requiredRisks": list(case["requiredRisks"]),
            "allowedPackageChecks": list(case["allowedPackageChecks"]),
            "baselinePackageChecks": baseline[case["case"]],
            "candidatePackageChecks": candidate[case["case"]],
        }
        for case in cases
    ]
    quality = {
        "reviews": reviews,
        **_totals(reviews, cases, assertion_families, retained_checks),
        "knownRegression": known_regression,
        "retainedChecks": retained_checks,
    }
    return _validate_quality(quality, cases, assertion_families, retained_checks, known_regression)


def build_pair_matrix(definition):
    """Create deterministic paired slots from the reviewed state, count, and arm order."""

    states = definition.get("states") if isinstance(definition, dict) else None
    pair_count = definition.get("pairsPerState") if isinstance(definition, dict) else None
    pair_order = definition.get("pairOrder") if isinstance(definition, dict) else None
    require(isinstance(states, list) and states and all(isinstance(state, str) and state for state in states),
            "study-states")
    require(isinstance(pair_count, int) and not isinstance(pair_count, bool) and pair_count > 0,
            "study-pair-count")
    require(
        isinstance(pair_order, dict) and set(pair_order) == {"odd", "even"}
        and pair_order["odd"] in {"baseline", "candidate"}
        and pair_order["even"] in {"baseline", "candidate"}
        and pair_order["odd"] != pair_order["even"],
        "study-pair-order",
    )
    return [
        {
            "state": state,
            "pair": pair,
            "first": pair_order["odd" if pair % 2 else "even"],
            "second": pair_order["even" if pair % 2 else "odd"],
        }
        for state in states
        for pair in range(1, pair_count + 1)
    ]
