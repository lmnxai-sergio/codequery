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
  on every command, target resolution (`-s` slnx/csproj/dir/walk-up), and an
  external-target battery.

D1–D7 encode the FIXED contract. Against an unfixed build (e.g. plain
`origin/main`) the corresponding cases FAIL — that is expected and correct;
do not weaken the assertions to make an unfixed build pass.

## Run

```bash
dotnet build -c Release          # build cq -> bin/Release/net11.0/cq
tests/run-tests.sh               # fixture battery only
CQ_TARGET=~/xiaomi/diadem-src tests/run-tests.sh   # + external battery
CQ_BIN=/path/to/other/cq tests/run-tests.sh        # test a different build
```

## Env vars and dependencies

- `CQ_BIN` — cq binary under test. Default: `<repo>/bin/Release/net11.0/cq`.
- `CQ_TARGET` — optional external target dir (e.g. `~/xiaomi/diadem-src`);
  when set and existing, the external battery also runs.
- Requires: `cq` (built), `python3` (JSON validation), `dotnet` (fixture).

## Known open issues (suite must NOT fail on them)

- **A1** — syntax mode does not split comma lists: no syntax-mode comma test.

- **A2** — syntax `inheritors` misses base lists on the line after a
  primary-constructor declaration: the fixture's `TimeoutWidgetException`
  encodes this; the syntax inheritors test asserts containment only.

## External battery caveat

Pinned counts (refs DbExecutor=5, callers DbExecutor=4,
implementors IEmailSendingService=1, inheritors ServiceProviderException=6,
inheritors Exception=11) were measured against diadem-src@2026-12-26 and may
drift as that repo evolves. Mismatches are reported as `ADVISORY-FAIL` and do
not affect the exit status.

Note: semantic `implementors` includes interfaces extending the target (per
fix-qa-defects): `implementors IWidget` = 2 (FastWidget + ITool);
`inheritors IWidget` = 1 (ITool only). The fixture pins this behavior.
