#!/usr/bin/env bash
# Reusable test suite for the cq CLI (CodeQuery).
# See tests/README.md for scope, env vars, and the encoded defect contract.
#
# Exit status: 0 only when every case passed (advisory failures excluded).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

CQ_BIN="${CQ_BIN:-$REPO_ROOT/bin/Release/net11.0/cq}"
CQ_TARGET="${CQ_TARGET:-}"

FIXTURE_ROOT="$SCRIPT_DIR/fixtures"
FIXTURE_SLNX="$FIXTURE_ROOT/Fixture.slnx"
FIXTURE_CSPROJ="$FIXTURE_ROOT/fixture/Fixture.csproj"
FIXTURE_DIR="$FIXTURE_ROOT/fixture"
FIXTURE_SUBDIR="$FIXTURE_ROOT/fixture"

PASS=0
FAIL=0
ADVISORY=0
FAILED_CASES=()
ADVISORY_CASES=()
SCRATCH_DIRS=()

CASE_NUM=0
CASE_DESC=""
CASE_FAILED=0
TMP_ERR="$(mktemp)"
TMP_BUILD="$(mktemp)"

cleanup() {
    rm -f "$TMP_ERR" "$TMP_BUILD"
    for d in "${SCRATCH_DIRS[@]:-}"; do
        [ -n "$d" ] && rm -rf "$d"
    done
}
trap cleanup EXIT

die() {
    echo "error: $*" >&2
    exit 2
}

[ -x "$CQ_BIN" ] || die "cq binary not found or not executable: $CQ_BIN (build first: dotnet build -c Release)"
command -v python3 >/dev/null 2>&1 || die "python3 is required for JSON validation"
command -v dotnet >/dev/null 2>&1 || die "dotnet is required to build the fixture solution"

# ---- fixture build ---------------------------------------------------------

if ! dotnet build "$FIXTURE_CSPROJ" --nologo -v q >"$TMP_BUILD" 2>&1; then
    cat "$TMP_BUILD" >&2
    die "fixture solution failed to build: $FIXTURE_CSPROJ"
fi

# ---- helpers ---------------------------------------------------------------

# run <args...>: execute cq, capturing OUT (stdout), ERR (stderr), CODE (exit).
run() {
    OUT="$("$CQ_BIN" "$@" 2>"$TMP_ERR")" && CODE=0 || CODE=$?
    ERR="$(cat "$TMP_ERR")"
}

# run_in <dir> <args...>: same as run but with cwd set to <dir>.
run_in() {
    local dir="$1"
    shift
    OUT="$(cd "$dir" && "$CQ_BIN" "$@" 2>"$TMP_ERR")" && CODE=0 || CODE=$?
    ERR="$(cat "$TMP_ERR")"
}

new_scratch_dir() {
    local d
    d="$(mktemp -d)"
    SCRATCH_DIRS+=("$d")
    printf '%s' "$d"
}

begin_case() {
    CASE_NUM=$((CASE_NUM + 1))
    CASE_DESC="$1"
    CASE_FAILED=0
}

fail_case() {
    CASE_FAILED=1
    echo "        x $1"
}

end_case() {
    if [ "$CASE_FAILED" -eq 0 ]; then
        PASS=$((PASS + 1))
        echo "PASS [$CASE_NUM] $CASE_DESC"
    else
        FAIL=$((FAIL + 1))
        FAILED_CASES+=("$CASE_NUM")
        echo "FAIL [$CASE_NUM] $CASE_DESC"
    fi
}

# Advisory variant: a failure means a pinned external-target count drifted;
# it is reported but does not affect the final exit status.
end_case_advisory() {
    if [ "$CASE_FAILED" -eq 0 ]; then
        PASS=$((PASS + 1))
        echo "PASS [$CASE_NUM] $CASE_DESC"
    else
        ADVISORY=$((ADVISORY + 1))
        ADVISORY_CASES+=("$CASE_NUM")
        echo "ADVISORY-FAIL [$CASE_NUM] $CASE_DESC (external count drift; see README)"
    fi
}

assert_exit() {
    if [ "$CODE" -ne "$1" ]; then
        fail_case "exit code $CODE, expected $1 (first stderr line: $(printf '%s' "$ERR" | head -n 1))"
    fi
}

assert_stdout_contains() {
    printf '%s' "$OUT" | grep -qF -- "$1" || fail_case "stdout does not contain: $1"
}

assert_stdout_not_contains() {
    printf '%s' "$OUT" | grep -qF -- "$1" && fail_case "stdout unexpectedly contains: $1" || true
}

assert_stderr_contains() {
    printf '%s' "$ERR" | grep -qF -- "$1" || fail_case "stderr does not contain: $1"
}

# Parses the "semantic: N result(s) ..." / "syntax: N result(s) ..." stderr line.
assert_result_count() {
    local n
    n="$(printf '%s' "$ERR" | sed -nE 's/^(semantic|syntax): ([0-9]+) result\(s\).*/\2/p' | head -n 1)"
    if [ -z "$n" ]; then
        fail_case "no 'N result(s)' line found on stderr"
        return
    fi
    if [ "$n" -ne "$1" ]; then
        fail_case "result count $n, expected $1"
    fi
}

assert_json_valid() {
    printf '%s' "$OUT" | python3 -m json.tool >/dev/null 2>&1 || fail_case "stdout is not valid JSON"
}

# D5: JSON Text must never be truncated (no U+2026 ellipsis).
assert_json_text_full() {
    if printf '%s' "$OUT" | grep -qF '…'; then
        fail_case "JSON output contains truncation ellipsis (U+2026)"
    fi
}

echo "cq test suite"
echo "  cq binary : $CQ_BIN"
echo "  fixture   : $FIXTURE_SLNX"
if [ -n "$CQ_TARGET" ] && [ -d "$CQ_TARGET" ]; then
    echo "  external  : $CQ_TARGET"
elif [ -n "$CQ_TARGET" ]; then
    echo "  external  : $CQ_TARGET (not found — external battery skipped)"
    CQ_TARGET=""
fi
echo

# ============================================================================
# Fixture battery (always runs)
# ============================================================================

echo "--- fixture battery: help / usage exit codes"
begin_case "no arguments prints usage on stderr and exits 2"
run
assert_exit 2
assert_stderr_contains "usage:"
end_case

begin_case "--help exits 0 and prints the command list"
run --help
assert_exit 0
assert_stderr_contains "Roslyn code query tool"
assert_stderr_contains "inheritors"
end_case

begin_case "unknown command exits 2 with a named error"
run -s "$FIXTURE_SLNX" widgets WidgetService
assert_exit 2
assert_stderr_contains "unknown command 'widgets'"
end_case

begin_case "command without query exits 2"
run -s "$FIXTURE_SLNX" symbols
assert_exit 2
end_case

begin_case "-s without a path exits 2"
run -s
assert_exit 2
assert_stderr_contains "--solution requires a path"
end_case

begin_case "empty query exits 2"
run -s "$FIXTURE_SLNX" symbols ""
assert_exit 2
assert_stderr_contains "empty query"
end_case

echo "--- fixture battery: D1 exit codes on zero results"
begin_case "semantic zero results exits 1 (baseline)"
run -s "$FIXTURE_SLNX" symbols DefinitelyNotARealSymbol
assert_exit 1
assert_stderr_contains "no symbols results for 'DefinitelyNotARealSymbol'"
assert_result_count 0
end_case

# D1: syntax mode must exit 1 on zero results (main returned 0).
begin_case "D1: syntax zero results exits 1"
run -s "$FIXTURE_SLNX" --syntax symbols DefinitelyNotARealSymbol
assert_exit 1
assert_result_count 0
end_case

# D1: auto syntax fallback must exit 1 on zero results (main returned 0).
begin_case "D1: auto-fallback zero results exits 1"
FALLBACK_DIR="$(new_scratch_dir)"
run -s "$FALLBACK_DIR" symbols WidgetService
assert_stderr_contains "falling back to syntax-only"
assert_result_count 0
assert_exit 1
end_case

echo "--- fixture battery: D2 refs include / callers exclude declarations"
# D2: refs must include the declaration site (main omitted it, giving 2).
begin_case "D2: refs WidgetService.RenderAsync = 3 (declaration + 2 calls)"
run -s "$FIXTURE_SLNX" refs WidgetService.RenderAsync
assert_exit 0
assert_result_count 3
assert_stdout_contains "RenderAsync(string s)"
end_case

begin_case "callers WidgetService.RenderAsync = 2 (declaration excluded)"
run -s "$FIXTURE_SLNX" callers WidgetService.RenderAsync
assert_exit 0
assert_result_count 2
assert_stdout_contains "Default.RenderAsync"
end_case

# D2 + declared-unused vs nonexistent: refs on an unreferenced type still
# returns its declaration and exits 0.
begin_case "D2: refs UnusedThing = 1 (declaration only, exit 0)"
run -s "$FIXTURE_SLNX" refs UnusedThing
assert_exit 0
assert_result_count 1
assert_stdout_contains "class UnusedThing"
end_case

begin_case "D2: refs WidgetService = 3 (declaration + 2 usages)"
run -s "$FIXTURE_SLNX" refs WidgetService
assert_exit 0
assert_result_count 3
end_case

begin_case "syntax refs WidgetService.WarmAsync = 3 (includes declaration)"
run -s "$FIXTURE_SLNX" --syntax refs WidgetService.WarmAsync
assert_exit 0
assert_result_count 3
assert_stdout_contains "private static Task<int> WarmAsync(string s)"
end_case

begin_case "syntax callers WidgetService.WarmAsync = 2 (declaration excluded)"
run -s "$FIXTURE_SLNX" --syntax callers WidgetService.WarmAsync
assert_exit 0
assert_result_count 2
assert_stdout_not_contains "private static Task<int> WarmAsync(string s)"
end_case

echo "--- fixture battery: D3 BCL inheritors + implementors/inheritors split"
# D3: inheritors must resolve BCL base types (main errored with
# "no type named 'Exception'").
begin_case "D3: inheritors Exception = 3 (all fixture exception types)"
run -s "$FIXTURE_SLNX" inheritors Exception
assert_exit 0
assert_result_count 3
assert_stdout_contains "WidgetException"
assert_stdout_contains "TimeoutWidgetException"
assert_stdout_contains "CheapWidgetException"
end_case

begin_case "inheritors WidgetException = 1 (TimeoutWidgetException)"
run -s "$FIXTURE_SLNX" inheritors WidgetException
assert_exit 0
assert_result_count 1
assert_stdout_contains "TimeoutWidgetException"
end_case

# Pinned to the fix-qa-defects build: semantic implementors lists interfaces
# extending the target too, so ITool is included (see README caveat).
begin_case "implementors IWidget lists FastWidget (and ITool per fixed build)"
run -s "$FIXTURE_SLNX" implementors IWidget
assert_exit 0
assert_result_count 2
assert_stdout_contains "FastWidget"
assert_stdout_contains "ITool"
end_case

begin_case "inheritors IWidget = 1 (ITool extends the interface)"
run -s "$FIXTURE_SLNX" inheritors IWidget
assert_exit 0
assert_result_count 1
assert_stdout_contains "ITool"
end_case

echo "--- fixture battery: D4 did-you-mean suggestions"
begin_case "semantic symbols typo prints did-you-mean on stderr"
run -s "$FIXTURE_SLNX" symbols WidgetServic
assert_exit 1
assert_stderr_contains "did you mean"
end_case

# D4: refs had no suggestions on main (only symbols/outline did).
begin_case "D4: semantic refs typo prints did-you-mean on stderr"
run -s "$FIXTURE_SLNX" refs WidgetServic
assert_exit 1
assert_stderr_contains "did you mean"
end_case

# D4: syntax mode suggests alternatives for substring matches.
begin_case "D4: syntax symbols substring typo prints did-you-mean"
run -s "$FIXTURE_SLNX" --syntax symbols WidgetServ
assert_exit 1
assert_stderr_contains "did you mean"
end_case

echo "--- fixture battery: D5 JSON full text"
# D5: --json Text must not be truncated. The LongSignature declaration line is
# over 200 chars; zzTailMarker sits beyond the old truncation point.
begin_case "D5: --json symbols carries the full >200-char declaration line"
run -s "$FIXTURE_SLNX" --json symbols ComputeCombinedWidgetScoreAsync
assert_exit 0
assert_json_valid
assert_json_text_full
assert_stdout_contains "zzTailMarker"
end_case

begin_case "human-readable symbols may truncate but keeps the line head"
run -s "$FIXTURE_SLNX" symbols ComputeCombinedWidgetScoreAsync
assert_exit 0
assert_stdout_contains "ComputeCombinedWidgetScoreAsync"
end_case

echo "--- fixture battery: D6 field bodies"
# D6: body on a field without initializer must return the full declaration
# (main returned the bare name "_refreshTicks").
begin_case "D6: body FastWidget._refreshTicks returns the full declaration"
run -s "$FIXTURE_SLNX" body FastWidget._refreshTicks
assert_exit 0
assert_stdout_contains "private readonly long _refreshTicks"
end_case

begin_case "D6: body WidgetCodes.NotFound returns modifiers and type"
run -s "$FIXTURE_SLNX" body WidgetCodes.NotFound
assert_exit 0
assert_stdout_contains "public static readonly WidgetError NotFound"
assert_stdout_contains "new WidgetError(1, \"not found\")"
end_case

begin_case "syntax body FastWidget._refreshTicks returns the full declaration"
run -s "$FIXTURE_SLNX" --syntax body FastWidget._refreshTicks
assert_exit 0
assert_stdout_contains "private readonly long _refreshTicks;"
end_case

echo "--- fixture battery: D7 no-solution cwd error"
# D7: with no -s and no solution in/above cwd, cq must print a clear stderr
# error and exit 2 quickly (main silently fell back and exited 0).
begin_case "D7: no solution in or above cwd -> stderr error + exit 2"
D7_DIR="$(new_scratch_dir)"
run_in "$D7_DIR" symbols WidgetService
assert_exit 2
assert_stderr_contains "no .slnx/.sln/.csproj found in or above"
end_case

echo "--- fixture battery: batching and qualified names"
begin_case "comma-list symbols batch resolves three names in one load"
run -s "$FIXTURE_SLNX" symbols WidgetService,IWidget,UnusedThing
assert_exit 0
assert_result_count 3
assert_stdout_contains "WidgetService.cs"
assert_stdout_contains "Widget.cs"
assert_stdout_contains "Misc.cs"
end_case

begin_case "comma-list outline batch = 9 signature lines"
run -s "$FIXTURE_SLNX" outline FastWidget,WidgetService
assert_exit 0
assert_result_count 9
assert_stdout_contains "FastWidget.RenderAsync"
assert_stdout_contains "WidgetService.WarmAsync"
end_case

begin_case "qualified namespace.name resolves (Fixture.WidgetService)"
run -s "$FIXTURE_SLNX" symbols Fixture.WidgetService
assert_exit 0
assert_result_count 1
assert_stdout_contains "public class WidgetService"
end_case

echo "--- fixture battery: --json on every command"
begin_case "--json symbols WidgetService is valid full JSON"
run -s "$FIXTURE_SLNX" --json symbols WidgetService
assert_exit 0
assert_json_valid
assert_json_text_full
assert_stdout_contains "WidgetService"
end_case

begin_case "--json callers WidgetService.WarmAsync is valid full JSON"
run -s "$FIXTURE_SLNX" --json callers WidgetService.WarmAsync
assert_exit 0
assert_json_valid
assert_json_text_full
assert_stdout_contains "WarmAsync"
end_case

begin_case "--json refs WidgetService is valid full JSON"
run -s "$FIXTURE_SLNX" --json refs WidgetService
assert_exit 0
assert_json_valid
assert_json_text_full
end_case

begin_case "--json implementors IWidget is valid full JSON"
run -s "$FIXTURE_SLNX" --json implementors IWidget
assert_exit 0
assert_json_valid
assert_json_text_full
end_case

begin_case "--json inheritors WidgetException is valid full JSON"
run -s "$FIXTURE_SLNX" --json inheritors WidgetException
assert_exit 0
assert_json_valid
assert_json_text_full
assert_stdout_contains "TimeoutWidgetException"
end_case

begin_case "--json outline WidgetService is valid full JSON"
run -s "$FIXTURE_SLNX" --json outline WidgetService
assert_exit 0
assert_json_valid
assert_json_text_full
end_case

begin_case "--json body WidgetService.WarmAsync is valid full JSON"
run -s "$FIXTURE_SLNX" --json body WidgetService.WarmAsync
assert_exit 0
assert_json_valid
assert_json_text_full
assert_stdout_contains "Task.FromResult"
end_case

echo "--- fixture battery: --syntax on every command"
# A1 (known open issue): comma lists are NOT tested in syntax mode.
# A2 (known open issue): syntax inheritors is NOT tested against
#     TimeoutWidgetException, whose base list sits on the line after its
#     primary-constructor declaration.
begin_case "syntax symbols WidgetService = 1"
run -s "$FIXTURE_SLNX" --syntax symbols WidgetService
assert_exit 0
assert_result_count 1
assert_stdout_contains "class WidgetService"
end_case

begin_case "syntax implementors IWidget finds FastWidget in the base list"
run -s "$FIXTURE_SLNX" --syntax implementors IWidget
assert_exit 0
assert_stdout_contains "FastWidget"
end_case

begin_case "syntax inheritors Exception finds same-line base lists"
# A2: TimeoutWidgetException is absent here by design (open issue), so no
# exact count is pinned — only the two same-line declarations are asserted.
run -s "$FIXTURE_SLNX" --syntax inheritors Exception
assert_exit 0
assert_stdout_contains "WidgetException : Exception"
assert_stdout_contains "CheapWidgetException : Exception"
end_case

begin_case "syntax outline WidgetService = 5 signature lines"
run -s "$FIXTURE_SLNX" --syntax outline WidgetService
assert_exit 0
assert_result_count 5
assert_stdout_contains "RenderAsync"
end_case

begin_case "syntax body WidgetService.WarmAsync returns the member body"
run -s "$FIXTURE_SLNX" --syntax body WidgetService.WarmAsync
assert_exit 0
assert_stdout_contains "Task.FromResult(s.Length)"
end_case

begin_case "syntax refs UnusedThing = 1 (declaration only)"
run -s "$FIXTURE_SLNX" --syntax refs UnusedThing
assert_exit 0
assert_result_count 1
assert_stdout_contains "class UnusedThing"
end_case

echo "--- fixture battery: target resolution variants"
begin_case "-s on the .slnx file resolves the fixture"
run -s "$FIXTURE_SLNX" symbols WidgetService
assert_exit 0
assert_result_count 1
end_case

begin_case "-s on the .csproj file resolves the fixture"
run -s "$FIXTURE_CSPROJ" symbols WidgetService
assert_exit 0
assert_result_count 1
end_case

begin_case "-s on the fixture directory resolves the fixture"
run -s "$FIXTURE_ROOT" symbols WidgetService
assert_exit 0
assert_result_count 1
end_case

begin_case "walk-up from a fixture subdirectory finds the .slnx"
run_in "$FIXTURE_SUBDIR" symbols WidgetService
assert_exit 0
assert_result_count 1
end_case

# ============================================================================
# External battery (only when CQ_TARGET points at an existing directory)
# ============================================================================

if [ -n "$CQ_TARGET" ]; then
    echo "--- external battery: $CQ_TARGET"
    echo "    (counts pinned to diadem-src@2026-12-26; drift is reported as advisory)"
    EXT_TARGET="$CQ_TARGET"

    begin_case "external symbols batch finds all four pinned types"
    run -s "$EXT_TARGET" symbols DbExecutor,AppErrorCodes,IEmailSendingService,ServiceProviderException
    assert_exit 0
    assert_stdout_contains "DbExecutor"
    assert_stdout_contains "AppErrorCodes"
    assert_stdout_contains "IEmailSendingService"
    assert_stdout_contains "ServiceProviderException"
    end_case

    begin_case "external outline DbExecutor returns member signatures"
    run -s "$EXT_TARGET" outline DbExecutor
    assert_exit 0
    assert_stdout_contains "DbExecutor"
    end_case

    begin_case "external body DbExecutor returns the type body"
    run -s "$EXT_TARGET" body DbExecutor
    assert_exit 0
    assert_stdout_contains "DbExecutor"
    end_case

    begin_case "external refs DbExecutor = 5 (pinned, advisory)"
    run -s "$EXT_TARGET" refs DbExecutor
    assert_exit 0
    assert_result_count 5
    end_case_advisory

    begin_case "external callers DbExecutor = 4 (pinned, advisory)"
    run -s "$EXT_TARGET" callers DbExecutor
    assert_exit 0
    assert_result_count 4
    end_case_advisory

    begin_case "external implementors IEmailSendingService = 1 (pinned, advisory)"
    run -s "$EXT_TARGET" implementors IEmailSendingService
    assert_exit 0
    assert_result_count 1
    end_case_advisory

    begin_case "external inheritors ServiceProviderException = 6 (pinned, advisory)"
    run -s "$EXT_TARGET" inheritors ServiceProviderException
    assert_exit 0
    assert_result_count 6
    end_case_advisory

    begin_case "external inheritors Exception = 11 (pinned, advisory)"
    run -s "$EXT_TARGET" inheritors Exception
    assert_exit 0
    assert_result_count 11
    end_case_advisory

    begin_case "external --json refs DbExecutor is valid full JSON"
    run -s "$EXT_TARGET" --json refs DbExecutor
    assert_exit 0
    assert_json_valid
    assert_json_text_full
    end_case

    begin_case "external D7: no solution in or above cwd -> exit 2"
    D7_DIR="$(new_scratch_dir)"
    run_in "$D7_DIR" symbols WidgetService
    assert_exit 2
    assert_stderr_contains "no .slnx/.sln/.csproj found in or above"
    end_case
fi

# ============================================================================
# Summary
# ============================================================================

echo
echo "summary: $PASS passed, $FAIL failed, $ADVISORY advisory (total cases: $CASE_NUM)"
if [ "$FAIL" -gt 0 ]; then
    echo "failed cases: ${FAILED_CASES[*]}"
fi
if [ "$ADVISORY" -gt 0 ]; then
    echo "advisory cases (external count drift, not a suite failure): ${ADVISORY_CASES[*]}"
fi
if [ "$FAIL" -gt 0 ]; then
    exit 1
fi
exit 0
