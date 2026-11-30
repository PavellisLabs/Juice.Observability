#!/usr/bin/env bash
# Gate 2's parity (core 2.0 M6): every name of the baseline (test/gate/baseline-6c235c4p.txt: the core's own tests, and its Console journeys,
# the last core before the first move) is accounted for by the union of the repositories:
#   tools/gate/parity-union.sh <baseline.txt> <trx dir>... -- <parity list>...
# A name is accounted for when it
#   - passed in a trx under the dirs given (a theory by its name with any arguments: every row must have passed, none failed);
#   - or is in a private repository's parity list: lines "name<TAB>repo" (tools/gate/parity-union.sh --list <repo> <trx dir>... writes one);
#   - or is in test/gate/retired.txt (env RETIRED=<file>) with a reason: "name<TAB>reason".
# A failed result anywhere is a miss, whatever else passed. STRICT=1 also counts a skipped test as a miss (default: a skip is seen, not passed).
#   tools/gate/parity-union.sh --list <repo> <trx dir>...   prints "name<TAB>repo" for every test that passed, one line each
# Exit 0 all accounted for, 1 a miss or a bad retired list, 2 bad input (a missing file, a dir with no trx).
exec node "$(dirname "$0")/parity-union.mjs" "$@"
