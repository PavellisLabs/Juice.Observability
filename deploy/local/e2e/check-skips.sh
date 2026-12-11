#!/usr/bin/env bash
# Strict-mode check of a .NET test log (xunit v3 in-process runner): every skipped test must be on the allowlist (expected-skips.txt), and no
# more tests may be "Not Run" than the allowlist's explicit ones. Prints what it found; exit 0 = clean, 1 = unexpected skips, 2 = bad input.
# A `norum` entry is a skip allowed only without Browser RUM (RUM=1 runs it, so there it must not skip).
#   check-skips.sh <dotnet-test.log> [expected-skips.txt]
set -uo pipefail
log=${1:?usage: check-skips.sh <dotnet-test.log> [expected-skips.txt]}
list=${2:-"$(dirname "$0")/expected-skips.txt"}
[[ -f "$log" && -f "$list" ]] || { echo "check-skips: missing $log or $list" >&2; exit 2; }

bad=0
declare -A kind reason
while IFS='|' read -r k name why; do
  k=$(echo "$k" | tr -d '[:space:]'); name=$(echo "$name" | tr -d '[:space:]'); why=$(echo "$why" | sed 's/^ *//; s/ *$//')
  [[ -z "$k" || "$k" == \#* ]] && continue
  [[ ( "$k" == skip || "$k" == explicit || "$k" == norum ) && -n "$name" && -n "$why" ]] || { echo "check-skips: bad line in $list: $k | $name | $why" >&2; exit 2; }
  if [[ "$k" == norum ]]; then [[ "${RUM:-0}" == 1 ]] && continue; k=skip; fi
  kind[$name]=$k; reason[$name]=$why
done < "$list"

explicit=0
for n in "${!kind[@]}"; do [[ "${kind[$n]}" == explicit ]] && explicit=$((explicit+1)); done

# A theory row reads "Class.Method(arg: value) [SKIP]": the allowlist names the method.
# A display-named test reads "Some name(...) [SKIP]": whatever comes before the first "(" is its name.
skipped=$(grep -E '^ +[^ ].* \[SKIP\]$' "$log" | sed -E 's/^ +([^(]*[^ (])(\(.*\))? \[SKIP\]$/\1/')
total_skipped=$(grep -E 'Total:' "$log" | tail -1 | sed -nE 's/.*Skipped: *([0-9]+).*/\1/p')
not_run=$(grep -E 'Total:' "$log" | tail -1 | sed -nE 's/.*Not Run: *([0-9]+).*/\1/p')

found=0
while IFS= read -r name; do
  [[ -z "$name" ]] && continue
  found=$((found+1))
  if [[ "${kind[$name]:-}" == skip ]]; then echo "expected skip: $name ($(echo "${reason[$name]}" | cut -c1-80))"
  else echo "UNEXPECTED skip: $name"; bad=$((bad+1)); fi
done <<< "$skipped"

# A skip the log doesn't name (a different reporter, a changed format) is still a skip.
if [[ -n "$total_skipped" && "$total_skipped" -gt "$found" ]]; then
  echo "UNEXPECTED: the summary counts $total_skipped skipped, the log names $found"; bad=$((bad+1))
fi
if [[ -n "$not_run" && "$not_run" -gt "$explicit" ]]; then
  echo "UNEXPECTED: $not_run test(s) Not Run, the allowlist expects at most $explicit explicit one(s)"; bad=$((bad+1))
elif [[ -n "$not_run" && "$not_run" -gt 0 ]]; then
  echo "expected Not Run: $not_run (explicit tests on the allowlist)"
fi
[[ $bad -eq 0 ]]
