"""Parse the shared schedule for the Issue #780 paired study."""

from dataclasses import dataclass

from evidence_ci_artifacts import require


STATES = ("warm", "cold")
ARMS = ("baseline", "candidate")


@dataclass(frozen=True)
class StudySchedule:
    """Immutable state, pair-count, threshold, and arm-order data."""

    states: tuple
    pairs_per_state: int
    minimum_pairs: int
    _odd_arm: str
    _even_arm: str

    def arms_for(self, pair):
        """Return arms for a one-based pair position within this schedule."""

        require(type(pair) is int and 1 <= pair <= self.pairs_per_state, "study-pair-position")
        return (self._odd_arm, self._even_arm) if pair % 2 else (self._even_arm, self._odd_arm)

    def matrix(self):
        """Return the existing ordered-dictionary representation of every timed pair."""

        rows = []
        for state in self.states:
            for pair in range(1, self.pairs_per_state + 1):
                first, second = self.arms_for(pair)
                rows.append({
                    "state": state,
                    "pair": pair,
                    "first": first,
                    "second": second,
                })
        return rows


def parse_schedule(definition):
    """Validate a study definition and return its exact ordered paired schedule.

    The definition must provide the ordered ``warm`` and ``cold`` states, an
    integer pair count and minimum in the range 20 through 128, and opposite
    ``baseline``/``candidate`` assignments for odd and even pair positions.
    """

    require(isinstance(definition, dict), "study-definition")

    states = definition.get("states")
    require(
        isinstance(states, list)
        and all(type(state) is str and state for state in states)
        and len(states) == len(set(states))
        and tuple(states) == STATES,
        "study-states",
    )

    pairs_per_state = definition.get("pairsPerState")
    require(
        type(pairs_per_state) is int and 20 <= pairs_per_state <= 128,
        "study-pair-count",
    )

    minimum_pairs = definition.get("minimumSuccessfulPairsPerState")
    require(
        type(minimum_pairs) is int and 20 <= minimum_pairs <= pairs_per_state,
        "study-minimum-pair-count",
    )

    pair_order = definition.get("pairOrder")
    require(
        isinstance(pair_order, dict)
        and set(pair_order) == {"odd", "even"}
        and all(type(pair_order[position]) is str and pair_order[position] in ARMS
                for position in ("odd", "even"))
        and pair_order["odd"] != pair_order["even"],
        "study-pair-order",
    )

    return StudySchedule(
        tuple(states),
        pairs_per_state,
        minimum_pairs,
        pair_order["odd"],
        pair_order["even"],
    )
