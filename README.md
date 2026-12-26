# codequery

cq — a Roslyn-backed CLI that lets AI coding agents navigate C# solutions without grepping or reading whole files. Symbols, outline, body, refs, callers, implementors, inheritors; batch names per query, did-you-mean hints on misses. Semantic answers, fewer tokens

An agent that greps and cats pays for every file it opens. cq answers the questions an agent actually asks — *where is this defined, what does it look like, who calls it* — with symbol-level answers instead of file dumps.

## Changelog

### 2026-12-26

- **Performance**
  - Parallelized compilation creation across projects (`Task.WhenAll` in the solution load) — ~11% faster solution load on multi-project solutions.
  - Enabled `PublishReadyToRun` for Release publishes — the published binary starts ~2.6× faster (0.09 s vs 0.24 s cold start).
- **Correctness fixes (from a full QA pass against a real solution)**
  - `--syntax` mode (and the automatic syntax fallback) now exit `1` on zero results, matching semantic mode; agents scripting on exit codes no longer misread "not found" as "success".
  - `refs` now includes declaration sites, as documented — previously it was identical to `callers`.
  - `inheritors` now resolves BCL base types (`inheritors Exception`) and lists solution-defined derived types.
  - Did-you-mean suggestions now fire for `refs`/`callers` misses and in syntax mode (prefix/substring matches).
  - `--json` output is no longer truncated at ~200 chars — machine consumers get full signatures (human-readable output still trims long lines).
  - `body` on a field without an initializer returns the full field declaration instead of the bare name.
  - Running with no `-s` from a directory with no solution/project in or above it now fails fast (`exit 2`) with a clear error instead of silently loading an empty cwd.
  - `--syntax` mode now splits comma-separated name lists for `symbols`/`outline` and warns on multi-name queries to single-name commands, matching semantic mode.
- **Test suite**
  - Added `tests/run-tests.sh`: 62-case reusable suite (52 fixture + 10 optional external-target cases) with a self-contained multi-project fixture solution, per-case timing, and richer failure diagnostics. Run `bash tests/run-tests.sh` after building; set `CQ_TARGET=<dir>` to add the external battery.

## Build

Requires the .NET 11 SDK.

```bash
dotnet build -c Release
# binary: bin/Release/net11.0/cq
```

For a faster-starting binary, publish instead — `PublishReadyToRun` is enabled
for Release, so the published binary ships pre-compiled (R2R) native code and
cuts cold start by roughly 2.5x:

```bash
dotnet publish -c Release -o <dir>
# binary: <dir>/cq (framework-dependent; needs the .NET 11 runtime installed)
```

Put it on `PATH`, alias it, or call it by full path. Works on Linux/macOS/Windows.

## Usage

```
cq [-s <dir|sln|slnx|csproj>] [--syntax] [-j] <command> <query>
```

Without `-s`, cq walks up from the current directory until it finds a `.sln`/`.slnx` (a bare `.csproj` in the current directory also works). If no project file is found in or above the cwd, cq prints an error on stderr and exits `2`. Query by **type or member name**, never by file name. Trailing `()` on methods is optional (`body RunAsync()` ≡ `body RunAsync`).

### Commands

| command | query form | returns |
|---|---|---|
| `symbols` | `Name[,Name2…]` | declaration line of every type/member matching the name(s) |
| `outline` | `Type[,Type2…]` | type header + one line per member signature, no bodies; nested types one level deep |
| `body` | `Type.Member` or `Type` | full source text of one member (or a whole type declaration) |
| `refs` | `Symbol` | every reference to the symbol, **including** its declaration |
| `callers` | `Type.Member` | usage sites **excluding** the declaration |
| `implementors` | `IInterface` | classes/structs/interfaces implementing it |
| `inheritors` | `Base` | types deriving from a base class (transitively) or extending an interface |

`Type.Member` targets a specific member; a bare name matches any type or member with that simple name. If a dotted name matches no full symbol, cq warns and falls back to simple-name matches.

### Example session

Against a fictional `acme-shop` solution:

```
$ cq symbols OrderService,IPaymentGateway
src/Orders/OrderService.cs:14: public class OrderService
src/Payments/IPaymentGateway.cs:7: public interface IPaymentGateway
```

```
$ cq outline OrderService
src/Orders/OrderService.cs:14: class Acme.Shop.Orders.OrderService
src/Orders/OrderService.cs:16:   public OrderService(IOrderRepository repository)
src/Orders/OrderService.cs:19:   public Receipt Place(Cart cart)
src/Orders/OrderService.cs:24:   public Money Total
src/Orders/OrderService.cs:31:   private static Receipt BuildReceipt(Cart cart)
```

```
$ cq body OrderService.Place
src/Orders/OrderService.cs:19 [method]
public Receipt Place(Cart cart)
{
    payments.Charge(cart.Total, cart.Id);
    var receipt = BuildReceipt(cart);
    repository.Save(receipt);
    return receipt;
}
```

```
$ cq callers OrderService.Place
src/Api/CheckoutEndpoint.cs:31: var receipt = orders.Place(cart);
src/Tests/OrderServiceTests.cs:57: var receipt = service.Place(cart);
```

```
$ cq refs IPaymentGateway
src/Payments/IPaymentGateway.cs:7: public interface IPaymentGateway
src/Orders/OrderService.cs:17: private readonly IPaymentGateway payments;
src/Payments/StripeGateway.cs:9: public class StripeGateway : IPaymentGateway
src/Payments/MockGateway.cs:8: public sealed class MockGateway : IPaymentGateway
```

```
$ cq implementors IPaymentGateway
src/Payments/StripeGateway.cs:9: class Acme.Shop.Payments.StripeGateway : Acme.Shop.IPaymentGateway
src/Payments/MockGateway.cs:8: sealed class Acme.Shop.Payments.MockGateway : Acme.Shop.IPaymentGateway
```

```
$ cq inheritors PaymentException
src/Payments/PaymentException.cs:22: sealed class Acme.Shop.InsufficientFundsException : Acme.Shop.PaymentException
src/Payments/PaymentException.cs:31: sealed class Acme.Shop.GatewayTimeoutException : Acme.Shop.PaymentException
```

Multi-line results (like `body`) print a `file:line [kind]` header followed by the source text; single-line results print as `file:line: text`.

### Batching — one load, many names

Every invocation pays one semantic load (~5 s on a mid-size solution). `symbols` and `outline` accept comma-separated names, so one call resolves all of them:

```bash
cq symbols OrderService,IPaymentGateway,Money,Receipt
cq outline OrderService,Receipt
```

Other commands take a single name (extra names are ignored with a warning). Chaining several cq calls in one shell line does **not** amortize the load — batch within a command instead.

### Misses are recoverable

A query that matches nothing prints ranked suggestions on **stderr** (prefix match → substring → edit distance ≤ 2 → camel-humps):

```
$ cq symbols OrdreService
warning: no symbols results for 'OrdreService'; did you mean: OrderService, OrdersEndpoint, OrderAudit?
semantic: 0 result(s) in 4912 ms
```

Exit codes: `0` = at least one name produced results, `1` = all queries were empty/failed, `2` = usage error. Don't discard stderr with `2>/dev/null` — the hints live there.

### Options

| option | meaning |
|---|---|
| `-s, --solution <path>` | target directory, `.sln`/`.slnx`, or `.csproj` (default: walk up from cwd) |
| `--syntax` | force syntax-only mode, skip the MSBuild load |
| `-j, --json` | JSON records on stdout; progress/diagnostics stay on stderr |
| `-h, --help` | help |

### Semantic vs syntax mode

By default cq loads the solution through MSBuild and answers with real Roslyn symbol binding. If the solution can't be loaded (missing restore, non-SDK projects), it prints a warning and falls back to syntax-only parsing of the `.cs` tree — and `--syntax` forces that mode. What you lose in syntax mode:

| | semantic (default) | syntax |
|---|---|---|
| name binding | full Roslyn binding — overloads, partial classes, generics resolved | name matching only |
| `callers` | all usage sites minus declaration | invocation sites only |
| `implementors` / `inheritors` | transitive through the whole hierarchy | direct base-list entries only |
| speed | seconds (one MSBuild load) | instant |
| requirements | restorable solution | source files only |

## Instructions for AI agents

Copy this block into your agent's rules or system prompt:

```text
C# code navigation — use cq before grep/cat:

1. DISCOVERY: `cq symbols Name1,Name2,Name3` — batch several candidate names
   into one call. Confirm names exist before reading any file.
2. SHAPE: `cq outline Type,OtherType` — read the member list before any body.
3. BODIES: `cq body Type.Member` — fetch exactly the member you need,
   not the whole file. For small types `cq body Type` is fine.
4. USAGE: `cq callers Type.Member` for call sites; `cq refs Symbol` for
   every reference. Never grep for usages of a known symbol.
5. HIERARCHY: `cq implementors IFoo` / `cq inheritors BaseClass`.
6. EMPTY RESULT: stderr lists "did you mean" suggestions — re-run cq with
   the suggested spelling. Only fall back to grep/rg when the corrected
   spelling also returns nothing.
7. COST: each invocation loads the solution once (~5 s). Batch names with
   commas inside ONE call; don't chain several cq invocations per shell line.
8. STDERR is part of the contract (progress, warnings, did-you-mean).
   Never pipe it to /dev/null.
9. Dotted queries: `body OrderService.Place` targets the method; a bare
   `Place` matches every member named Place. Trailing `()` is optional.

When grep IS the right tool: free-text search across comments/strings,
regex patterns, or looking for a string you can't map to a symbol name.
```
