# NS compiler — navigation

F# (.NET 10) compiler for the NS golf language: source → LLVM IR → native binary via clang. All code in `src/`;
files compile in the order listed in `src/NS.fsproj`. User-facing language reference: `src/SPEC.md` (keep it in
sync with syntax changes); tour: `README.md`.

## Build / test

```shell
cd src
dotnet run -c Release -- test tests        # golden tests: tests/*.ns vs *.out (stdin from *.in)
dotnet run -c Release -- test tests/no_spacing -s   # programs for the option that turns spacing-as-precedence off
dotnet run -c Release -- test examples     # bigger programs (Dijkstra, BFS, ...)
dotnet run -c Release -- <stage> f.ns      # tokens | ast | core | typed | repr | ll — dump one stage
NS_ASAN=1 dotnet run -c Release -- f.ns    # ASan/LSan: checks reference counting
```

The `ns` on PATH is an installed copy (`~/.local/bin/ns` → `~/.local/share/ns/ns`), not this build: after every
feature, reinstall it with `dotnet publish src -c Release -o ~/.local/share/ns` (from the repo root).

**Every language change** (syntax, semantics, stdlib) also needs, in the same commit/session: `src/SPEC.md`; the VS Code
extension `src/vscode/` (grammar keywords/operators, snippets); the NS skill `~/.claude/skills/ns/SKILL.md` (cheat sheet,
idioms, gotchas — fix anything the change made wrong); and the system reinstall above.

New feature → add `tests/<milestone>_<name>.ns` + `.out`. A `.err` file instead expects a compile error
(the message after `path:`, with the source line and caret); see `tests/e_*`. `runtime.c` is compiled to `obj/.../runtime.ll`
by the `CompileRuntime` target in `NS.fsproj`.

## Pipeline (one file per stage)

| stage | file | in → out | look here for |
|---|---|---|---|
| 1 | `Lexer.fs` | text → `Token list` | every context-sensitive decision: `m{` map vs `{` block, `f[` filter vs `[` literal, `/{` `\{` fold/scan, `${` sort, `${` sort, `FOLDOP`/`SCANOP` (`/+`), `~{` while, `?{` `?[` match (`?[..]:` stays a ternary), `-` number vs minus, `#` comment vs length, operator sections (`sectionOps`, inserts `_`), newline continuation |
| 2 | `Parser.fs` | tokens → surface AST (`Ast.Expr`/`Stmt`) | recursive descent, one member per precedence level (`Expr` ternary → `Or` … `Pow` → `Prefix` → `Postfix` → `Primary` → `Base`). `f:args` calls only when `isFunc` (builtins + `Stdlib.names` + names assigned a block). `.method`, `@` index, `import` splicing, `SectionBlock` (`x{int}` = `x{int:_}`), `RangeEnd` (`0..n-1`), `GroupAhead` (`(s1; s2)` → `EGroup`), else-less ternary in `Expr` |
| — | `Ast.fs` | | token + surface AST types, `CompileError`/`fail`, printers |
| 3 | `Desugar.fs` | AST → `Core` (untyped) | type-free sugar: interpolation → `+`, ranges/slices → calls, `[x]**n` → `repeat`, parallel assign via temps, `_ @ $` renamed to fresh per-block vars, fold ops `/>` `/<` → `If`; `inlineRanges`/`fuseChains`: a range or single-use iteration chain stored in a variable is moved into its consumer, so Lower fuses it (no array) |
| — | `Core.fs` | | core IR: `Ty` (with `THole` unification vars), `E`/`K`, `S`, `Iter` |
| 4 | `Typer.fs` | core → typed core (`Typer.Program`) | inference + unification, left-operand conversion (`conv`, `typeBin`), scopes/captures (`Frame`, `propagateCaptures`), monomorphising blocks per call site (`userCall`, `Inst`), primitives in `builtin` (`print`, casts, `neg`, `len`, `has`, `set`…), runtime stdlib in `stdCall` |
| — | `Lower.fs` | | type-directed rewrites the typer invokes: `iter` (fuses map/filter/fold/scan chains into one loop), `broadcast` (array arithmetic), `convArr` |
| — | `Unknowns.fs` | | queries with an unknown (`x@i > 3`, i undefined) → the filter they stand for, and the errors for a misplaced unknown; called by `Typer.expandQuery`/`typeAt`, which knows what is undefined |
| 4b | `Opt.fs` | typed core → typed core | effect summaries; LICM, static-argument hoisting, pure-call CSE, dead pure code, borrowed parameters, in-place `x = x{f}` (FBIP), string building (`ns_sb_*` builder for `.join` of loops, 3+-part `+`, `s = s + e` loops) |
| 5 | `Repr.fs` | | memory layout per type: `llty` register type, `storage`/`esz` in containers, `desc` runtime descriptor, value vs boxed tuples |
| 6 | `Codegen.fs` | typed core → LLVM IR text | `generate`; refcount retain/release, inline element access |
| 6b | `CGen.fs` | typed core → C text | twin of `Codegen.fs` (same refcounting/layouts, goto control flow); `ns c f.ns`, `--c` on run/build/test, `$CC` (default `cc`) |
| — | `Program.fs` | | CLI (`main`), `pipeline` stage dumps, `build` (clang), `test` runner, `help` |

## Runtime and stdlib

- `runtime.c` — the whole runtime: refcounted heap objects with a 16-byte `{rc, descriptor}` header, descriptor
  strings (`I F S B A<t> M<k><v> H<t> Q<t> P<t> T<t> K<k><t> U.. V..`, documented at the top), arrays, hash map/set,
  Q/PQ, strings, print/tostr, sort, stdlib functions.
- **Adding a stdlib function** = write it in `runtime.c` with a `//@ name (params) result [= c_symbol]` comment. Follow it with a `//? one-line description` (shown in VS Code hovers via `ns doc`).
  `Stdlib.fs` parses those comments; the parser and typer pick it up automatically. No F# change needed.
- **A generator** (streams instead of returning an array) has result `*T`: `//@ name (params) *T`, written
  `GEN ns_name(params..., SINK) { … if (!YIELD(v)) return 0; … return 1; }` (`YIELDP(p)` for a pointer to storage;
  free what you hold before `return 0`; elements are lent, so release a fresh string/tuple after yielding it). See the
  macros after `cpy` in `runtime.c`. Generators are stream sources in `Typer.fs` (`genCall`, next to `lazyCall`); a call
  that is not in a chain becomes an identity map (`Typer.stdCall`), whose loop builds the array.
- Typer-only primitives (`neg`, `len`, …, in `Typer.builtin`) are *not* in `Parser.builtins`, so users can't
  call them by name.

## Other dirs

- `src/examples/` — larger programs with `.out` (and `.in`) files; also golden tests.
- `src/bench/` — NS vs Rust vs Python, `bench.sh`.
- `src/tests/lib/` — files used by the import test.
- `src/vscode/` — VS Code extension: grammar, live error squiggles via `ns check`, hovers via `ns doc` (stdlib) and `ns types` (variable types, recorded in `Typer.hovers`) (symlink it into `~/.vscode/extensions/ns-lang`).
