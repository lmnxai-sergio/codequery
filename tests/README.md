# cq test suite — reusable QA battery for the `cq` CLI (Roslyn-backed C# navigation)

## What it covers

- Help/usage exit-code semantics (0 / 1 / 2).
- **D1** — syntax mode and auto syntax fallback exit 1 on zero results.
- **D2** — `refs` includes declarations, `callers` excludes them
  (`refs = callers + declarations`); a declared-but-unused symbol refs to
  exactly its declaration with exit 0.
- **D3** — `inheritors` resolves BCL base types (`Exception`).
- **D4** — near-miss typos print a `did you mean` line on stderr (semantic
  symbols/refs; syntax substring matches).
- **D5** — `--json` output is never truncated (no U+2026); human output may
  truncate at ~200 chars.
- **D6** — `body` on fields returns the full declaration, not the bare name.
- **D7** — no `-s` and no solution in/above cwd: clear stderr error, exit 2.
- Batching (comma lists, semantic only), qualified names, `--json`/`--syntax`
  on every command, target resolution (`-s` slnx/csproj/dir/walk-up), a
  multi-project fixture battery, and an external-target battery.

D1–D7 encode the FIXED contract. Against an unfixed build (e.g. plain
`origin/main`) the corresponding cases FAIL — that is expected and correct;
do not weaken the assertions to make an unfixed build pass.

## Output format

- Every `PASS`/`FAIL`/`ADVISORY-FAIL` line ends with a per-case duration
  column, e.g. `PASS [12] desc [  2.41s]` (2 decimals, space-padded).
- The `summary:` line carries the total battery runtime as an extra field:
  `summary: 40 passed, 12 failed, 0 advisory (total cases: 52; total time: 79.28s)`.
  All previously existing fields are unchanged, so existing parsing
  (`passed/failed/advisory`, `total cases:`, `failed cases:`,
  `advisory cases:`) keeps working; only the duration values vary between
  runs.

## Multi-project fixture

`Fixture.slnx` contains **two independent projects**: `fixture/Fixture.csproj`
(namespace `Fixture`) and `fixture2/Fixture2.csproj` (namespace `Fixture2`,
with `SecondWidget` and `SecondCodes`). There is deliberately **no
ProjectReference** between them: the goal is multiple compilations in a single
solution load, exercising parallel `GetCompilationAsync` ordering. The
multi-project cases (end of the fixture battery) pin cross-project symbol
resolution, comma-list batching across projects, and determinism: the
`outline WidgetService,SecondWidget` query runs twice in the same battery and
must return the identical result count and identical first output line both
times — an ordering regression under parallel load would show up as
nondeterministic output between the two runs.

### Case numbering caveat

Case numbers are a single global counter. Adding the four multi-project cases
at the end of the fixture battery (cases 49–52) shifted the **external battery**
case numbers from 49–58 to **53–62**. External-battery references in QA
reports must use the new numbers; the fixture battery's own numbers 1–48 are
unchanged.

## Run

```bash
dotnet build -c Release          # build cq -> bin/Release/net11.0/cq
tests/run-tests.sh               # fixture battery only
CQ_TARGET=/path/to/your-sln-dir tests/run-tests.sh  # + external battery
CQ_BIN=/path/to/other/cq tests/run-tests.sh         # test a different build
```

When setting `CQ_TARGET`, replace `/path/to/your-sln-dir` with the actual
path to a **.NET C# solution you want to test against** — a directory
containing a `.sln`/`.slnx` (or a single `.csproj`), restorable with the
installed .NET SDK. The external battery runs cq against that solution the
same way you would use it on your own code.

## Env vars and dependencies

- `CQ_BIN` — cq binary under test. Default: `<repo>/bin/Release/net11.0/cq`.
- `CQ_TARGET` — optional external target dir. When set and existing, the
  external battery also runs against it. The battery's queries and pinned
  counts reference **diadem-src**, an internal project used as the sample
  during development — it is not part of this repo. Point `CQ_TARGET` at any
  solution you have; the queries will only match if it happens to contain the
  same symbol names (the fixture battery is the self-contained, always-green
  part — the external battery is an optional smoke test for a real solution).
- Requires: `cq` (built), `python3` (JSON validation), `dotnet` (fixture).

## Known open issues (suite must NOT fail on them)

- **A1** — syntax mode does not split comma lists: no syntax-mode comma test.

- **A2** — syntax `inheritors` misses base lists on the line after a
  primary-constructor declaration: the fixture's `TimeoutWidgetException`
  encodes this; the syntax inheritors test asserts containment only.

## External battery caveat

The external battery's queries and pinned counts (refs DbExecutor=5, callers
DbExecutor=4, implementors IEmailSendingService=1, inheritors
ServiceProviderException=6, inheritors Exception=11) were measured against
**diadem-src**, an internal project used as the development sample — it is
not part of this public repo. Against any other solution, the symbol-specific
queries will mostly miss (advisory failures, not suite failures); the
generic cases (batch query exits cleanly, `--json` validity, the D7
no-solution check) still exercise real behavior. If you want a fully
meaningful external run, either adapt the pinned symbol names to your own
solution or just rely on the fixture battery. Mismatches are reported as
`ADVISORY-FAIL` and never affect the exit status.

Note: semantic `implementors` includes interfaces extending the target (per
fix-qa-defects): `implementors IWidget` = 2 (FastWidget + ITool);
`inheritors IWidget` = 1 (ITool only). The fixture pins this behavior.

## Worktree-copy recipe caveat

Copying `tests/` into a worktree is safe since `CodeQuery.csproj` excludes
`tests/**` from the root compile glob (fixture sources can no longer break
the root build with CS0579, nor leak into the cq binary). However, stale
`tests/fixtures/*/bin` and `obj` directories still bloat the copy — exclude
them, e.g. `rsync -a --exclude 'tests/fixtures/*/bin' --exclude
'tests/fixtures/*/obj' tests/ /tmp/worktree/tests/`, or `rm -rf
tests/fixtures/fixture{,2}/{bin,obj}` in the destination after copying.
