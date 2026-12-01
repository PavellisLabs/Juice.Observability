#!/usr/bin/env bash
# Gate 5 (core 2.0 M6): nothing that moved out of the core is still in it. Scans src/, console/ and deploy/ of a checkout for the moved names
# (test/gate/moved-names.txt: whole identifiers, case sensitive) and allows only
#   - a file matched by a glob of test/gate/moved-residue-allow.txt ("<path glob><TAB or two spaces><reason>"; a glob without "/" matches a file name,
#     * stays inside a folder, ** crosses them), and
#   - an occurrence in a comment (a line that starts with //, ///, /*, *, # or <!--, or the part of a line after " // ").
# src/Juice.Observability.Data/Migrations/ (history, designers, the snapshot) is not scanned; a Migrations or build folder anywhere else is. Every allow entry must still match a file that has a hit: a stale entry fails, so the list can't hide a later return of a moved type.
#   tools/gate/moved-residue.sh [repo root]        env MOVED_NAMES=<file> MOVED_ALLOW=<file> override the lists (the selftest's fixtures)
# Exit 0 clean, 1 a hit outside the allowance or a stale or reasonless entry, 2 bad input.
exec node "$(dirname "$0")/moved-residue.mjs" "$@"
