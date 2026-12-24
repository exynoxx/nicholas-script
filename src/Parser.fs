/// Stage 2: tokens -> surface AST. Recursive descent, one function per precedence level.
module Parser

open System.Collections.Generic
open Ast

/// language primitives plus every function declared in runtime.c (see Stdlib.fs)
let builtins = set [ "print"; "println"; "int"; "float"; "str"; "bool"; "set"; "Q"; "PQ"; "BT"; "memo"; "once"; "ret"; "one"; "take1"; "isint"; "isfloat"; "isstr" ] + Stdlib.names
let private zeroArity = Stdlib.zeroArity
let private compounds = set [ "+="; "-="; "*="; "**="; "/="; "%="; "^^="; "++="; "&="; "|="; "^="; "<<="; ">>="; ">>>="; "??=" ]

/// Keywords of other languages: a statement starting with one gets a hint.
let private foreign =
    let fn = "define a function as f x = x*2 (or f = {_*2})"
    dict [ "if", "NS has no 'if': write cond ? a : b (or cond ? a)"
           "else", "NS has no 'else': write cond ? a : b"
           "for", "NS has no 'for': iterate with a block, e.g. 0..n{println:_} or xs{...}"
           "while", "NS has no 'while' keyword: write cond ~{ body }"
           "return", "NS has no 'return': a block's value is its last expression"
           "def", fn; "fn", fn; "func", fn; "function", fn; "lambda", fn
           "let", "declare a variable by assigning it: x = 1"; "var", "declare a variable by assigning it: x = 1"
           "const", "declare a variable by assigning it: x = 1" ]

/// Can this token start an expression? (then a missing operator or ',' is the likely mistake)
let private startsExpr (t: Tok) =
    match t with
    | INT _ | FLOAT _ | STR _ | BOOL _ | ID _ -> true
    | SYM("(" | "[" | "{" | "%[" | "Q[" | "PQ[" | "BT[") -> true
    | _ -> false

/// `c ? a` without `:` runs a only when c holds
let private onlyIf c a = ETern(c, EGroup [ SExpr a; SExpr(ECall("%void", [])) ], ECall("%void", []))

/// Implicit names (_ _1 @ $) are never assigned, so `{_=p}` / `[=p]` compare.
let private assignable (name: string) = not (name.StartsWith "_" || name = "@" || name = "$")

/// `x@%i` wraps around: `x@(i % #x)` (floor modulo, so -1 is the last element)
let private wrapIndex x i = EIndex(x, EBin("%", i, EUn("#", x)))
/// In a map block a bare top-level `_ = e` writes the value back (Lower.iter); a parenthesised `(_ = e)` or a
/// section `{=e}` is a comparison, so it is wrapped in a group, which that write-back does not match.
let private compared e = match e with EBin("=", EVar "_", _) -> EGroup [ SExpr e ] | e -> e

/// Does statement s leave its block early: an arrow, `ret`, `cond ? ret: v`?
let rec private leaves (s: Stmt) =
    match s with
    | SExpr(EVar "ret") -> true
    | SExpr(ECall(f, _)) -> f = callMark + "ret"
    | SExpr(ETern(_, EGroup(s :: _), ECall("%void", []))) -> leaves s
    | _ -> false

let private opensBracket (s: string) = s.EndsWith "(" || s.EndsWith "[" || s.EndsWith "{"

/// Directory of the file being parsed, and every file already imported (each is included once).
type private Imports = { dir: string; seen: HashSet<string> }

/// A hole of a string pattern: a name, then maybe a conversion (`{x}`, `{n:int}`, `{bs/","}`); name, rest, rest's offset.
let private hole (src: string) =
    let m = System.Text.RegularExpressions.Regex.Match(src, @"^\s*([A-Za-z_][A-Za-z0-9_]*)(.*)$", System.Text.RegularExpressions.RegexOptions.Singleline)
    if m.Success then Some(m.Groups.[1].Value, m.Groups.[2].Value, m.Groups.[2].Index) else None

/// `"{a}:{b}"` is a string pattern (in an assignment's target or a base case): every hole is a name
let private isStrPattern (parts: Part list) =
    parts |> List.exists (function Code _ -> true | _ -> false)
    && parts |> List.forall (function Code(src, _, _) -> (hole src).IsSome | Lit _ -> true)

/// The columns in scope: the variables declared with some (`e(u,v) = …`), and the names that are columns in the current block.
type private Columns = { declared: Map<string, string list>; here: Set<string> }

type private Pat =
    | PName of string
    | PLit of Expr
    | PStr of Part list * int // a string pattern, its token index
    | PGroup of bool * Pat list // is an array, items
    | PGuard of string * string * int * int // `n<2`, `p in seen`: name, operator, operand's first token and end

/// Precedence levels of the binary operators, loosest first (SPEC §3). `!` sits between logic and comparisons.
let [<Literal>] private Comparison = 5
let private level (t: Tok) =
    match t with
    | SYM "??" -> 1
    | SYM "|" -> 2
    | SYM "^" -> 3
    | SYM "&" -> 4
    | SYM("=" | "!=" | "<" | ">" | "<=" | ">=") | ID "in" -> Comparison
    | SYM("<<" | ">>" | ">>>") -> 6
    | SYM("+" | "-" | "++") -> 7
    | SYM("*" | "**" | "/" | "%") -> 8
    | SYM "^^" -> 9
    | _ -> 0

/// Spacing is precedence: this much is added to the level of an operator without whitespace around it, so it binds
/// tighter than every operator with some.
let private unspaced = 20

/// `ns -s` turns that off: whitespace then never matters, only the levels above.
let mutable spacing = true

type private Parser(tokens: Token[], fnames: HashSet<string>, shadowed: HashSet<string>, params: HashSet<string>, stdAliases: Dictionary<string, string>, nextId: int ref, columns: Columns ref, imports: Imports) =
    let mutable pos = 0
    /// the operator of the assignment whose left side is being parsed (-1: none)
    let mutable lvaluesEnd = -1
    /// base-case clauses (`f 0 [a, b] = a`) waiting for f's general definition: arity, guard statements, memo on one of them
    let clauses = Dictionary<string, int * Stmt list * bool>()
    let peek () = tokens.[pos].tok
    let line () = tokens.[pos].line
    let advance () = pos <- pos + 1
    let isSym s = peek () = SYM s
    let accept s = if isSym s then (advance (); true) else false
    /// Is token j the `_` the lexer put before a section's operator?
    let insertedAt j = tokens.[j].tok = ID "_" && tokens.[j].line = tokens.[j + 1].line && tokens.[j].col = tokens.[j + 1].col
    /// Does the operator (or a call's `:`) at token j bind tighter for having no whitespace around it?
    let tight j = spacing && not (tokens.[j].gap || tokens.[j + 1].gap)
    /// Does the operator at token j belong to the range end before it: `0..n-1`, but not `0..n - 1`?
    let inRange j = tight j || not spacing
    /// Records token j's position as e's, for typer errors.
    let mark j (e: Expr) = (setPos e (tokens.[j].line, tokens.[j].col); e)
    /// Fails at token j; a missing thing at the end of a line is reported after the line's last token.
    let errAt j msg =
        match tokens.[j].tok with
        | TERM | EOF when j > 0 ->
            let mutable k = j - 1
            while k > 0 && tokens.[k].tok = TERM do k <- k - 1
            if tokens.[k].line = tokens.[j].line then failAt tokens.[j].line tokens.[j].col msg
            else failAt tokens.[k].line -1 msg
        | _ -> failAt tokens.[j].line tokens.[j].col msg
    let err msg = errAt pos msg
    let found () =
        let t = peek ()
        match t with
        | ID kw when foreign.ContainsKey kw -> $"'{kw}'; {foreign.[kw]}"
        | SYM "->" -> "'->': a map literal is [k->v, ...], with no prefix"
        | _ -> describeTok t + (if startsExpr t then " (missing an operator or ','?)" else "")
    let expect s = if not (accept s) then err ($"expected '{s}' but found {found ()}")
    // a builtin name assigned a value (`max = 3`) or used as a parameter is a variable in the rest of its block
    let isColumn name = columns.Value.here.Contains name
    let isFunc name = not (isColumn name) && (fnames.Contains name || (builtins.Contains name && not (shadowed.Contains name)))
    let isParam name = params.Contains name && not (isColumn name)
    /// a parameter may be bound to a block: sections `x[c]` / `x[!c]` mark it, and the typer calls it only if it is one
    let isSection name = isFunc name || isParam name
    /// The columns of a block's source, the variable declared with them, and whether `${}` sorted it since: a filter, sort
    /// or slice keeps the elements.
    let rec columnsOf src =
        match src with
        | EVar n when not (isColumn n) -> columns.Value.declared.TryFind n |> Option.map (fun cols -> cols, n, false)
        | EColumns(x, _, _) | EIter(IFilter, x, _) | EMatch(_, x, _) | EIndex(x, ERange _) -> columnsOf x
        | ESort(x, _) -> columnsOf x |> Option.map (fun (cols, n, _) -> cols, n, true)
        | _ -> None
    /// Parses a block over src with its columns in scope.
    let over src sort (parse: unit -> Stmt list) =
        match columnsOf src with
        | None -> src, parse ()
        | Some(cols, n, sorted) ->
            let saved = columns.Value
            columns.Value <- { saved with here = saved.here + (set cols).Remove "_" }
            let body = parse ()
            columns.Value <- saved
            EColumns(src, cols, (if sort || sorted then Some n else None)), body
    /// Parses with names as a function's parameters: they hide builtins and columns.
    let withParams (names: string list) parse =
        let saved, savedParams, savedColumns = HashSet shadowed, HashSet params, columns.Value
        for n in names do
            if builtins.Contains n then shadowed.Add n |> ignore
            if n <> "_" then params.Add n |> ignore
        columns.Value <- { declared = savedColumns.declared |> Map.filter (fun n _ -> not (List.contains n names)); here = savedColumns.here - set names }
        let r = parse ()
        shadowed.Clear(); shadowed.UnionWith saved
        params.Clear(); params.UnionWith savedParams
        columns.Value <- savedColumns
        r
    let markCall (mark: string) f args =
        match stdAliases.TryGetValue f with
        | true, b -> ECall(b, args)
        | _ -> ECall(mark + f, args)
    let aliasStd a f =
        if stdAliases.ContainsKey f || (builtins.Contains f && not (fnames.Contains f) && not (zeroArity.Contains f)) then
            stdAliases.[a] <- (match stdAliases.TryGetValue f with | true, b -> b | _ -> f)
            fnames.Add a |> ignore

    member p.Program() =
        p.DeclareFunctions(0)
        let body = p.Stmts EOF
        for KeyValue(f, _) in clauses do fail 0 $"base case of '{f}' without a general definition `{f} a b = …` after it"
        if peek () <> EOF then err ($"unexpected {describeTok (peek ())}")
        body

    /// Forward references: every `f a b = …`, `f = {…}` and `f = memo:…` at the top level of the program, or of the
    /// block starting at token `from`, is a function name from the start, so functions can call ones defined later
    /// (mutual recursion, also between functions nested in one block).
    member p.DeclareFunctions(from: int) =
        let saved = pos
        let mutable depth = 0
        let mutable stmtStart = true
        let mutable j = from
        while j < tokens.Length && depth >= 0 do
            if stmtStart && depth = 0 then
                pos <- if tokens.[j].tok = ID "memo" || tokens.[j].tok = ID "once" || tokens.[j].tok = ID "lazy" then j + 1 else j // `memo f a = …`, `lazy f = {…}`
                match p.FnDefAhead(), tokens.[pos].tok with
                | Some(f, _, _), _ -> fnames.Add f |> ignore
                | None, _ when (p.ClauseAhead()).IsSome -> fnames.Add (let f, _, _ = (p.ClauseAhead()).Value in f) |> ignore
                | None, ID f when pos + 2 < tokens.Length && tokens.[pos + 1].tok = SYM "="
                                  && (tokens.[pos + 2].tok = SYM "{" || tokens.[pos + 2].tok = SYM "?[" || tokens.[pos + 2].tok = ID "memo" || tokens.[pos + 2].tok = ID "once") -> fnames.Add f |> ignore
                | _ -> ()
            match tokens.[j].tok with
            | SYM s when opensBracket s -> depth <- depth + 1
            | SYM(")" | "]" | "}") -> depth <- depth - 1
            | _ -> ()
            stmtStart <- tokens.[j].tok = TERM
            j <- j + 1
        pos <- saved

    member p.Stmts(closer: Tok) : Stmt list =
        let out = ResizeArray<Stmt>()
        // a statement `a = b` whose left side can't be assigned compares; only a block's last one has a use
        let mutable unused = None
        let noop () =
            unused |> Option.iter (fun j ->
                errAt j "can't assign to this: only names, x@i and a, b can be assigned; a comparison here has no effect")
        // the last arrow `c => v`; when it is also the last statement, nothing follows to be its else: `c ? v` (void)
        let mutable lastArrow = None
        let mutable go = true
        while go do
            while peek () = TERM do advance ()
            if peek () = closer || peek () = EOF then go <- false
            elif peek () = ID "import" then
                // import "file.ns": splice the file's statements here (path relative to this file)
                advance ()
                match peek () with
                | STR [ Lit file ] ->
                    advance ()
                    let path = System.IO.Path.GetFullPath(System.IO.Path.Combine(imports.dir, file))
                    if not (System.IO.File.Exists path) then errAt (pos - 1) ($"import: file not found: {path}")
                    if imports.seen.Add path then
                        imported.Value.Add(System.IO.Path.GetRelativePath(System.IO.Directory.GetCurrentDirectory(), path))
                        let toks = Lexer.lex (System.IO.File.ReadAllText path) (imported.Value.Count * fileLines + 1) 1
                        let sub = Parser(Array.ofList toks, fnames, shadowed, params, stdAliases, nextId, columns, { imports with dir = System.IO.Path.GetDirectoryName path })
                        out.AddRange(sub.Program())
                | t -> err ($"import expects a file name string, found {describeTok t}")
            else
                noop ()
                let start, at = peek (), pos
                out.Add(SLine(line ()))
                let s =
                    if p.Ahead(SYM "=>") && p.ClauseAhead().IsNone && p.FnDefAhead().IsNone then
                        let c, v = p.Arrow()
                        lastArrow <- Some(out.Count, c, v)
                        SExpr(mark at (ETern(c, EGroup [ SExpr(ECall(callMark + "ret", [ v ])); SExpr(ECall("%void", [])) ], ECall("%void", []))))
                    // a filter's last statement is its predicate, so `xs[a@_ = b@_ & c]` compares (earlier statements still
                    // assign), or with commas its buckets
                    elif closer = SYM "]" && p.LastBefore closer
                         && (match p.AssignAhead() with Some("=", _) -> true | None | Some(":=", _) -> p.Ahead(SYM ",") | _ -> false) then
                        match p.Conditions() with
                        | [ e ] -> SExpr e // no comma, or one inside a call: `xs[f:_,1]`
                        | _ when Seq.exists leaves out -> errAt at "no arrow or ret before a filter's buckets: write the condition as a test, e.g. xs[_<0, >9, _]"
                        | tests when tests |> List.take (tests.Length - 1) |> List.contains (EVar "_") -> errAt at "the bucket `_` takes every element left, so it must be the last one"
                        | tests -> SExpr(ECall("%buckets", List.map p.SectionTest tests))
                    else p.Stmt()
                out.Add s
                // `_ = e` in a map body writes the element
                unused <-
                    match s, start with
                    | SExpr(EBin("=", _, _)), ID n when not (assignable n) -> None
                    | SExpr(EBin("=", _, _)), _ -> Some at
                    | _ -> None
                if peek () = TERM then advance ()
                elif peek () <> closer then
                    match start with
                    | ID kw when foreign.ContainsKey kw -> err ($"unexpected {describeTok (peek ())} after '{kw}'; {foreign.[kw]}")
                    | _ when isSym ":" && (match tokens.[pos - 1].tok with ID f -> shadowed.Contains f || isColumn f | _ -> false) ->
                        let (ID f) = tokens.[pos - 1].tok in errAt (pos - 1) $"'{f}' is a variable here, not a function"
                    | _ when isSym ":" && (match tokens.[pos - 1].tok with ID _ -> true | _ -> false) ->
                        let (ID f) = tokens.[pos - 1].tok
                        if columns.Value.declared.ContainsKey f then errAt (pos - 1) $"'{f}' is not a function: {f}(a,b) = … names columns, a function needs a space: {f} (a,b) = …"
                        let hint = didYouMean f (Seq.append fnames builtins)
                        errAt (pos - 1) (if hint <> "" then $"'{f}' is not a function{hint}" else $"'{f}' is not a function: define it with a block, e.g. f = {{_+1}}")
                    | _ -> err ($"expected end of statement, found {found ()}")
        if closer = EOF then noop ()
        match lastArrow with
        | Some(k, c, v) when out |> Seq.skip (k + 1) |> Seq.forall (function SLine _ -> true | _ -> false) ->
            out.[k] <- SExpr(ETern(c, v, ECall("%void", [])))
        | _ -> ()
        List.ofSeq out

    /// `test {, test}`: an arrow's, a `?[ ]` arm's or a filter's buckets. A leading comparison or `in` tests `_`;
    /// `bare` makes a test of any other expression (given its first token).
    member p.Tests(bare: int -> Expr -> Expr) : Expr list =
        let test () =
            match peek () with
            | t when level t = Comparison -> p.Climb(EVar "_", 0, 0)
            | _ -> (let start = pos in bare start (p.Expr()))
        let tests = ResizeArray [ test () ]
        while accept "," do tests.Add(test ())
        List.ofSeq tests

    /// The tests of an arrow or of buckets: a bare literal compares `_` with it, anything else is a condition.
    member p.Conditions() =
        p.Tests(fun _ e ->
            match e with
            | EInt _ | EFloat _ | EStr _ | EUn("-", (EInt _ | EFloat _)) -> EBin("=", EVar "_", e)
            | e -> e)

    /// `test => value` in a block or group: if test holds, the block's value is value and the rest is skipped
    /// (`test ? ret: value`; what follows is the else). A leading comparison or `in` tests `_` (`>9 => …`), a bare
    /// literal compares `_` with it (`0 => …`), `a, b => v` takes either, and `=` on the left compares. The value is
    /// a statement (`c => n += 1`, value-less) or `{ stmts }`, whose last expression is the value.
    member p.Arrow() : Expr * Expr =
        let tests = p.Conditions()
        expect "=>"
        let c = List.reduce (fun a b -> EBin("|", a, b)) tests
        let value =
            if isSym "{" then
                advance ()
                let body = p.Block "}"
                match body |> List.filter (function SLine _ -> false | _ -> true) |> List.tryLast with
                | Some(SExpr _) -> EGroup body
                | _ -> EGroup(body @ [ SExpr(ECall("%void", [])) ])
            else
                match p.Stmt() with
                | SExpr e -> e
                | st -> EGroup [ st; SExpr(ECall("%void", [])) ]
        c, value

    member p.Block(closer: string) =
        if closer = "}" then p.DeclareFunctions pos
        let saved, savedColumns = HashSet shadowed, columns.Value
        let body = p.Stmts(SYM closer)
        expect closer
        shadowed.Clear(); shadowed.UnionWith saved
        columns.Value <- savedColumns
        body

    /// Function section: a body that is just a function name calls it on `_`, so `x{int}` is `x{int:_}`; `x[!ws]` is `x[!ws:_]`;
    /// `x[!{..}]` binds the negated block to a hidden name and calls it on `_`.
    member p.SectionBlock(closer: string) = p.Section(p.Block closer)

    /// `x{{..}}` = `x{_{..}}`: maps each inner array
    member p.MapSection(block: Stmt list) =
        match block with
        | [ SLine l; SExpr(EBlock(_, [], body)) ] when (match List.tryLast body with Some(SExpr(EUn("!b", _))) -> false | _ -> true) ->
            [ SLine l; SExpr(EIter(IMap, EVar "_", p.MapSection body)) ]
        | block -> p.Section block

    member p.Section(block: Stmt list) =
        match block with
        | [ SLine l; SExpr(EVar f) ] when isSection f -> [ SLine l; SExpr(markCall nameMark f [ EVar "_" ]) ]
        | [ SLine l; SExpr(EBlock(id, [], body) as b) ] when (match List.tryLast body with Some(SExpr(EUn("!b", _))) -> true | _ -> false) ->
            let f = $"not'{id}"
            [ SLine l; SAssign([ EVar f ], [ b ]); SExpr(ECall(callMark + f, [ EVar "_" ])) ]
        | [ SLine _; SExpr(ECall(f, [ EBlock(_, [], body) ])) ] when f.StartsWith negMark -> body
        | body -> body

    member p.Stmt() : Stmt =
        // `?? stmt`: skip the statement if it fails at runtime (missing key, index out of range, ...)
        if accept "??" then SExpr(EUn("??", EGroup [ p.Stmt(); SExpr(EInt 0L) ])) else
        match peek (), tokens.[pos + 1].tok with
        | STR parts, SYM "=" when isStrPattern parts ->
            // `"{a}:{n:int}" = s`: t = unfmt: s, [texts], 1; a = t@0; n = (t@1).int
            let at = pos
            pos <- pos + 2
            let lits, holes = p.StrPattern(parts, at)
            let rhs = p.Expr()
            nextId.Value <- nextId.Value + 1
            let t = EVar $"pat'{nextId.Value}"
            let assigns =
                holes |> List.mapi (fun i (n, conv) ->
                    if n = "_" then []
                    else
                        if builtins.Contains n && not (fnames.Contains n) then shadowed.Add n |> ignore
                        [ SAssign([ EVar n ], [ conv (EIndex(t, EInt(int64 i))) ]) ])
            SExpr(EGroup(SAssign([ t ], [ ECall("unfmt", [ rhs; EArr(List.map EStr lits); EInt 1L ]) ]) :: List.concat assigns @ [ SExpr(EInt 0L) ]))
        | _ ->
        // `memo f a b = body` is `f = memo:{body}` with named parameters
        let memo = peek () = ID "memo" && (pos <- pos + 1; p.FnDefAhead().IsSome || p.ClauseAhead().IsSome || (pos <- pos - 1; false))
        // `once f a b = body` is `f = once:{body}`
        let once = not memo && peek () = ID "once" && (pos <- pos + 1; p.FnDefAhead().IsSome || (pos <- pos - 1; false))
        // `lazy f a = body` / `lazy f = {…}`: `f = lazy:{…}` (lazy is not callable by name)
        let lazyAt = pos
        let lazy' =
            peek () = ID "lazy" && pos + 2 < tokens.Length && (match tokens.[pos + 1].tok, tokens.[pos + 2].tok with ID _, _ -> true | _ -> false)
            && (pos <- pos + 1
                p.FnDefAhead().IsSome || tokens.[pos + 1].tok = SYM "=" || (pos <- pos - 1; false))
        let wrap fn = if memo then ECall("memo", [ fn ]) elif once then ECall("once", [ fn ]) elif lazy' then ECall("lazy", [ fn ]) else fn
        match p.ClauseAhead() with
        | Some(f, pats, eq) -> p.Clause(f, pats, eq, memo)
        | None ->
        match p.FnDefAhead() with
        | Some(f, ps, eq) ->
            // `f a b = body` is `f = {body}` with a, b naming _1, _2; a `{…}` body holds statements
            let defAt = pos
            pos <- eq + 1
            fnames.Add f |> ignore
            nextId.Value <- nextId.Value + 1
            let id = nextId.Value
            let body = withParams (List.concat ps) (fun () -> if accept "{" then p.Block "}" else [ SLine(line ()); SExpr(p.Expr()) ])
            // `memo` on a base case memoizes the whole function
            let wrap = match clauses.TryGetValue f with | true, (_, _, true) when not lazy' -> (fun fn -> ECall("memo", [ fn ])) | _ -> wrap
            let body =
                match clauses.TryGetValue f with
                | true, (n, gs, _) ->
                    clauses.Remove f |> ignore
                    if n <> List.length ps then errAt defAt $"'{f}' has {List.length ps} parameters but its base cases have {n}"
                    gs @ body
                | _ -> body
            let fn = EBlock(id, ps, body)
            SAssign([ EVar f ], [ wrap fn ])
        | None ->
        match p.ColumnsAhead() with
        | Some(x, cols, eq) ->
            let named = cols |> List.filter ((<>) "_")
            if List.distinct named <> named then err $"a column name appears twice in '{x}'"
            pos <- eq + 1
            if isSym "{" then err $"{x}(a,b) = … names columns of a collection; a function needs a space: {x} (a,b) = …"
            let rhs = p.Expr()
            if builtins.Contains x && not (fnames.Contains x) then shadowed.Add x |> ignore
            columns.Value <- { columns.Value with declared = columns.Value.declared.Add(x, cols) }
            SColumns(x, cols, rhs)
        | None ->
        match p.AssignAhead() with
        | Some("=", op) ->
            let lvs = p.LValues op
            expect "="
            match lvs with
            | [ EVar f ] when isSym "{" || isSym "?[" || ((peek () = ID "memo" || peek () = ID "once") && tokens.[pos + 1].tok = SYM ":") -> fnames.Add f |> ignore
            | _ -> ()
            let rhs =
                match lvs with
                | [ EVar _ ] when isSym "?[" -> // `f = ?[ arms ]` is `f = { _ ?[ arms ] }`
                    advance ()
                    nextId.Value <- nextId.Value + 1
                    let id = nextId.Value
                    [ EBlock(id, [], [ SExpr(p.MatchFilter(EVar "_")) ]) ]
                | _ -> p.ExprList 0
            match lvs, rhs with
            | [ EVar f ], [ ECall(g, _) ] when g.StartsWith negMark -> fnames.Add f |> ignore // g = !ws
            | [ EVar f ], [ EBlock _ ] -> fnames.Add f |> ignore // g = !{..}
            | [ EVar a ], [ EVar f ] when stdAliases.ContainsKey f || (isFunc f && not (fnames.Contains f)) -> aliasStd a f
            | [ EVar a ], [ EVar f ] when fnames.Contains f -> fnames.Add a |> ignore
            | _ -> for lv in lvs do (match lv with EVar a when builtins.Contains a && not (fnames.Contains a) -> shadowed.Add a |> ignore | _ -> ())
            match lvs, rhs with
            | [ EVar f ], [ EBlock _ as fn ] when lazy' -> SAssign([ EVar f ], [ wrap fn ])
            | _ when lazy' -> errAt lazyAt "lazy marks a function: lazy f x = … or lazy f = {…}"
            | [ EVar a ], [ EVar _ ] when stdAliases.ContainsKey a -> SExpr(EInt 0L)
            | _ -> SAssign(lvs, rhs)
        | Some(op, at) when op <> ":=" ->
            let lv = (p.LValues at).Head
            expect op
            SCompound(op.Substring(0, op.Length - 1), lv, p.Expr())
        | _ ->
            let e = p.Expr()
            if accept "~{" then SWhile(e, p.Block "}") else SExpr e

    /// Is token `at` inside a ternary's then-branch at this bracket depth: an earlier `?` of the
    /// statement that no `:` answers yet? A `:` right after a function or parameter name is a call, not an answer.
    member p.InThen(at: int) =
        let mutable k, d, pending, colons = at - 1, 0, 0, 0
        while k >= 0 && tokens.[k].tok <> TERM && d >= 0 do
            match tokens.[k].tok with
            | SYM(")" | "]" | "}") -> d <- d + 1
            | SYM s when opensBracket s -> d <- d - 1
            | SYM "?" when d = 0 -> if colons > 0 then colons <- colons - 1 else pending <- pending + 1
            | SYM ":" when d = 0 && not (k > 0 && (match tokens.[k - 1].tok with ID g -> isSection g | _ -> false)) ->
                colons <- colons + 1
            | _ -> ()
            k <- k - 1
        pending > 0

    /// Is the name at token j called, `f:`? A parameter may be a block passed in (`apply f x = f: x`, `{_1: _2}`), except
    /// where the `:` ends the then-branch of a ternary (`c ? a : b`, `_ > 3 ? _ : 0`).
    member p.IsCall(j: int) =
        match tokens.[j].tok with
        | ID name when tokens.[j + 1].tok = SYM ":" ->
            isFunc name || ((isParam name || (name.StartsWith "_" && Seq.forall System.Char.IsAsciiDigit (name.Substring 1))) && not (p.InThen j))
        | _ -> false

    /// `name param {param} =` starts a function definition: Some(name, params, index of `=`).
    /// A param is a name or `(a, b, …)`, which unpacks a tuple or array argument (`_` skips an element).
    member p.FnDefAhead() = if p.ColumnsAhead().IsSome then None else p.HeadAhead()

    /// `e(u,v,w) =`, with no space before the `(`, names the columns of e: Some(e, columns, index of `=`).
    member p.ColumnsAhead() =
        let t, paren = tokens.[pos], tokens.[min (pos + 1) (tokens.Length - 1)]
        let modifier = pos > 0 && (match tokens.[pos - 1].tok with ID("memo" | "once" | "lazy") -> true | _ -> false)
        match t.tok with
        | ID x when not modifier && paren.tok = SYM "(" && paren.line = t.line && paren.col = t.col + x.Length ->
            match p.HeadAhead() with
            | Some(_, [ _ :: _ :: _ as cols ], eq) -> Some(x, cols, eq)
            | _ -> None
        | _ -> None

    /// The tokens of a function definition's head, whatever the spacing.
    member p.HeadAhead() =
        let name j = match tokens.[j].tok with ID n when assignable n -> Some n | _ -> None
        let rec group j acc =
            let name j = if tokens.[j].tok = ID "_" then Some "_" else name j // `_` skips an element
            match name j, tokens.[j + 1].tok with
            | Some n, SYM "," -> group (j + 2) (n :: acc)
            | Some n, SYM ")" -> Some(List.rev (n :: acc), j + 2)
            | _ -> None
        let param j =
            match name j with
            | Some n -> Some([ n ], j + 1)
            | None when tokens.[j].tok = SYM "(" -> group (j + 1) []
            | None -> None
        let rec pars j acc =
            match param j with
            | Some(ps, j) -> pars j (ps :: acc)
            | None -> List.rev acc, j
        match name pos with
        | Some f when not (foreign.ContainsKey f) ->
            match pars (pos + 1) [] with
            | ps, j when not ps.IsEmpty && tokens.[j].tok = SYM "=" -> Some(f, ps, j)
            | _ -> None
        | _ -> None

    /// `name pattern {pattern} =` with a literal somewhere: a base case of f (`f 0 (1, x) [a, b] = a + x`).
    /// A pattern is a name, `_`, a literal, `(p, …)` (a tuple) or `[p, …]` (an array of exactly that length).
    member p.ClauseAhead() : (string * Pat list * int) option =
        // a guard's operand: atoms (a literal, a name, a bracket group, with prefix - #) joined by @ . .. + - * / %
        let rec operand j =
            let rec atom j =
                match tokens.[j].tok with
                | SYM("-" | "#") -> atom (j + 1)
                | INT _ | FLOAT _ | STR _ | BOOL _ | ID _ -> Some(j + 1)
                | SYM s when opensBracket s ->
                    let mutable k, depth = j + 1, 1
                    while depth > 0 && tokens.[k].tok <> EOF do
                        match tokens.[k].tok with
                        | SYM s when opensBracket s -> depth <- depth + 1
                        | SYM(")" | "]" | "}") -> depth <- depth - 1
                        | _ -> ()
                        k <- k + 1
                    Some k
                | _ -> None
            atom j |> Option.bind (fun k ->
                match tokens.[k].tok with
                | SYM("@" | "." | ".." | "+" | "-" | "*" | "/" | "%") -> operand (k + 1)
                | _ -> Some k)
        let rec pat j =
            match tokens.[j].tok with
            | ID n when assignable n && (match tokens.[j + 1].tok with SYM("<" | ">" | "<=" | ">=" | "!=") | ID "in" -> true | _ -> false) ->
                let op = match tokens.[j + 1].tok with SYM op -> op | _ -> "in"
                operand (j + 2) |> Option.map (fun k -> PGuard(n, op, j + 2, k), k)
            | ID n when n = "_" || assignable n -> Some(PName n, j + 1)
            | INT n -> Some(PLit(EInt n), j + 1)
            | FLOAT x -> Some(PLit(EFloat x), j + 1)
            | BOOL b -> Some(PLit(EBool b), j + 1)
            | STR [] -> Some(PLit(EStr ""), j + 1)
            | STR [ Lit s ] -> Some(PLit(EStr s), j + 1)
            | STR parts when isStrPattern parts -> Some(PStr(parts, j), j + 1)
            | SYM "-" -> (match tokens.[j + 1].tok with INT n -> Some(PLit(EInt -n), j + 2) | FLOAT x -> Some(PLit(EFloat -x), j + 2) | _ -> None)
            | SYM("(" | "[" | "f[" as o) ->
                let close = if o = "(" then ")" else "]"
                let rec items j acc =
                    if tokens.[j].tok = SYM close && (o <> "(" || not (List.isEmpty acc)) then Some(PGroup(o <> "(", List.rev acc), j + 1) else
                    match pat j with
                    | Some(x, k) when tokens.[k].tok = SYM "," -> items (k + 1) (x :: acc)
                    | Some(x, k) when tokens.[k].tok = SYM close -> items k (x :: acc)
                    | _ -> None
                items (j + 1) []
            | _ -> None
        let rec lit x = match x with PLit _ | PStr _ | PGuard _ -> true | PName _ -> false | PGroup(arr, xs) -> arr || List.exists lit xs
        let rec pats j acc =
            match pat j with
            | Some(x, k) -> pats k (x :: acc)
            | None -> List.rev acc, j
        match tokens.[pos].tok with
        | ID f when assignable f && not (foreign.ContainsKey f) && not (builtins.Contains f) ->
            match pats (pos + 1) [] with
            | ps, j when List.exists lit ps && tokens.[j].tok = SYM "=" -> Some(f, ps, j)
            | _ -> None
        | _ -> None

    /// A base case becomes a hidden function `f'k` of its pattern's names, and a guard `cond ? ret: f'k: names`
    /// that f's general definition puts first in its body.
    member p.Clause(f, pats: Pat list, eq, memo) =
        let l = line ()
        pos <- eq + 1
        let conds, binds, guards = ResizeArray(), ResizeArray(), ResizeArray()
        let rec walk v x =
            match x with
            | PName "_" -> ()
            | PName n -> binds.Add(n, v)
            | PGuard(n, op, s, e) -> (binds.Add(n, v); guards.Add(n, op, s, e))
            | PLit e -> conds.Add(EBin("=", v, e))
            | PStr(parts, at) ->
                // ponytail: each hole re-runs the match; bind the pieces once if patterns with many holes get hot
                let lits, holes = p.StrPattern(parts, at)
                let pieces = ECall("unfmt", [ v; EArr(List.map EStr lits); EInt 0L ])
                conds.Add(EBin(">", EUn("#", pieces), EInt 0L))
                holes |> List.iteri (fun i (n, conv) -> if n <> "_" then binds.Add(n, conv (EIndex(pieces, EInt(int64 i)))))
            | PGroup(arr, xs) ->
                if arr then conds.Add(EBin("=", EUn("#", v), EInt(int64 xs.Length)))
                xs |> List.iteri (fun i x -> walk (EIndex(v, EInt(int64 i))) x)
        pats |> List.iteri (fun i x -> walk (EVar $"_{i + 1}") x)
        let names = binds |> Seq.map fst |> List.ofSeq
        if List.distinct names <> names then errAt eq $"a name appears twice in a base case of '{f}'"
        let guardTest, body = withParams names (fun () ->
         // guards may use any of the clause's names (`f a b<a = …`): they run in a hidden function of them, after the shape tests
         let guardTest =
            guards |> Seq.map (fun (n, op, s, e) ->
                if tokens.[e].tok = SYM "f[" then errAt e "a guard in a base case compares a parameter with a simple operand: n<2, i>=#xs, p in seen"
                // ClauseAhead found where the operand ends, so spacing can't: `n<a + 1 = …` compares with a+1
                let operand = Array.append tokens.[s .. e - 1] [| { tokens.[e] with tok = TERM }; { tokens.[e] with tok = EOF } |]
                let rhs = Parser(operand, fnames, shadowed, params, stdAliases, nextId, columns, imports).Expr()
                if op = "in" then EHas(rhs, EVar n) else EBin(op, EVar n, rhs))
            |> Seq.toList
         guardTest, (if accept "{" then p.Block "}" else [ SLine(line ()); SExpr(p.Expr()) ]))
        let guardDef =
            match guardTest with
            | [] -> []
            | gs ->
                nextId.Value <- nextId.Value + 1
                let g = $"{f}'g{nextId.Value}"
                fnames.Add g |> ignore
                conds.Add(ECall(callMark + g, List.ofSeq (Seq.map snd binds)))
                [ SAssign([ EVar g ], [ EBlock(nextId.Value, names |> List.map (fun n -> [ n ]), [ SLine l; SExpr(List.reduce (fun a b -> EBin("&", a, b)) gs) ]) ]) ]
        // a later condition indexes into what an earlier one checked the length of: `c1 ? c2 : F`, not `c1 & c2`
        let cond = Seq.reduceBack (fun c rest -> ETern(c, rest, EBool false)) conds
        nextId.Value <- nextId.Value + 1
        let id = nextId.Value
        let value, def =
            if names.IsEmpty then EGroup body, SExpr(EInt 0L)
            else
                let h = $"{f}'{id}"
                fnames.Add h |> ignore
                ECall(callMark + h, List.ofSeq (Seq.map snd binds)), SAssign([ EVar h ], [ EBlock(id, names |> List.map (fun n -> [ n ]), body) ])
        let guard = SExpr(ETern(cond, EGroup [ SExpr(ECall(callMark + "ret", [ value ])); SExpr(ECall("%void", [])) ], ECall("%void", [])))
        let n, gs, m = match clauses.TryGetValue f with | true, c -> c | _ -> pats.Length, [], false
        if n <> pats.Length then errAt eq $"base cases of '{f}' have different numbers of parameters"
        clauses.[f] <- (n, gs @ [ SLine l; guard ], m || memo)
        let def = if guardDef.IsEmpty then def else SExpr(EGroup(guardDef @ [ def; SExpr(EInt 0L) ]))
        if p.ContinuesDef f then def
        else
            // only base cases: the last one's value is the body, and no match is a runtime error
            clauses.Remove f |> ignore
            fnames.Add f |> ignore
            let fail = ECall("panic", [ EStr $"no base case of '{f}' matches" ])
            let body = gs @ [ SLine l; SExpr(onlyIf (EUn("!", cond)) fail); SExpr value ]
            nextId.Value <- nextId.Value + 1
            let fn = EBlock(nextId.Value, List.init n (fun i -> [ $"arg'{i + 1}" ]), body)
            SExpr(EGroup [ def; SAssign([ EVar f ], [ (if m || memo then ECall("memo", [ fn ]) else fn) ]); SExpr(EInt 0L) ])

    /// Does the next statement go on defining f: another base case of it, or its general definition?
    member p.ContinuesDef f =
        let saved = pos
        while tokens.[pos].tok = TERM do pos <- pos + 1
        if tokens.[pos].tok = ID "memo" || tokens.[pos].tok = ID "once" || tokens.[pos].tok = ID "lazy" then pos <- pos + 1
        let r =
            (match p.ClauseAhead() with Some(g, _, _) -> g = f | None -> false)
            || (match p.FnDefAhead() with Some(g, _, _) -> g = f | None -> false)
        pos <- saved
        r

    /// Does `lvalue {, lvalue} =` (or `lvalue op=`) start here? Walks the tokens LValues would take; Some(operator, its index).
    member p.AssignAhead() : (string * int) option =
        let tok j = tokens.[j].tok
        // past one token, or a whole bracket group
        let skip j =
            match tok j with
            | SYM s when opensBracket s ->
                let mutable j, depth = j + 1, 1
                while depth > 0 do
                    match tok j with
                    | SYM s when opensBracket s -> depth <- depth + 1
                    | SYM(")" | "]" | "}") -> depth <- depth - 1
                    | _ -> ()
                    j <- j + 1
                j
            | _ -> j + 1
        // past the arguments of an unspaced call: up to what ends it (see Args); None if a spaced `g: ` in them takes the rest
        let rec args j =
            match tok j with
            | TERM | EOF | SYM(")" | "]" | "}" | "=>") -> Some j
            | SYM("?" | "?[") when not (tight j) -> Some j
            | SYM s when s = ":=" || compounds.Contains s -> Some j
            | t when level t > 0 && not (tight j) -> Some j
            | ID _ when tok (j + 1) = SYM ":" && not (tight (j + 1)) && (tok (j - 1) = SYM "." || p.IsCall j) -> None
            | _ -> args (skip j)
        // an index operand: prefixes, a Base (a spaced `f: ` call there swallows any `=`), maybe `..` and a range end
        let rec atom j =
            match tok j with
            | SYM("-" | "#") -> atom (j + 1)
            | ID _ when tok (j + 1) = SYM ":" -> if p.IsCall j && tight (j + 1) then args (j + 2) else None
            | _ -> Some(skip j)
        let rec rangeEnd j =
            atom j |> Option.bind (fun j -> match tok j with SYM("+" | "-" | "*" | "**" | "/" | "%") when inRange j -> rangeEnd (j + 1) | _ -> Some j)
        let operand j = atom j |> Option.bind (fun j -> if tok j = SYM ".." then rangeEnd (j + 1) else Some j)
        let rec indices j = if tok j = SYM "@" || tok j = SYM "@%" then operand (j + 1) |> Option.bind indices else Some j
        let rec lvs j n =
            match tok j with
            | ID name when assignable name ->
                indices (j + 1) |> Option.bind (fun j -> if tok j = SYM "," then lvs (j + 1) (n + 1) else Some(j, n))
            | _ -> None
        match lvs pos 1 with
        | _ when tok pos = SYM "(" ->
            // `(a,b) = t`: a parenthesised destructuring
            match lvs (pos + 1) 1 with
            | Some(j, n) when n > 1 && tok j = SYM ")" && tok (j + 1) = SYM "=" -> Some("=", j + 1)
            | _ -> None
        | Some(j, _) when tok j = SYM "=" -> Some("=", j)
        | Some(j, 1) -> (match tok j with SYM op when op = ":=" || compounds.Contains op -> Some(op, j) | _ -> None)
        | _ -> None

    /// The left side of the assignment whose operator AssignAhead found at `op`: in `out@key:x := 1` the call's argument is
    /// x, not `x := 1`.
    member p.LValues(op: int) =
        let saved = lvaluesEnd
        lvaluesEnd <- op
        let one () =
            match peek () with
            // any name may be (re)defined, so user functions can shadow built-ins; implicit names never
            | ID name when assignable name ->
                let mutable e = mark pos (EVar name)
                advance ()
                let mutable go = true
                while go do
                    if accept "@" then e <- EIndex(e, p.IndexOperand())
                    elif accept "@%" then e <- wrapIndex e (p.IndexOperand())
                    else go <- false
                e
            | t -> err ($"cannot assign to {describeTok t}")
        let paren = accept "("
        let rest = ResizeArray [ one () ]
        while accept "," do rest.Add(one ())
        if paren then expect ")"
        lvaluesEnd <- saved
        List.ofSeq rest

    /// A call's arguments, from its `:`. `f: a + b` takes everything; `f:a + b` only unspaced operators, so ` +` ends
    /// the call. Commas always continue it, however they are spaced.
    member p.Args() =
        let min = if tight pos then unspaced else 0
        advance ()
        p.ExprList min

    member p.ExprList(min: int) =
        let items = ResizeArray [ p.ExprFrom min ]
        while accept "," do
            // the lexer put a section's `_` before this operator: `xs[f:_, >p]` means a second bucket, but f takes it
            if insertedAt pos then
                errAt (pos + 1) $"a call takes everything after its ':' as arguments; before another test, write it in parentheses: (f: x), {describeTok(tokens.[pos + 1].tok).Trim '\''} …"
            items.Add(p.ExprFrom min)
        List.ofSeq items

    member p.Expr() : Expr = p.ExprFrom 0

    /// An expression of the operators that bind at least as tightly as `min` (see Power), `?` and `?[` included.
    member p.ExprFrom(min: int) : Expr =
        // `lv := e` assigns inside an expression (a ternary branch, a filter); its value is lv's new value
        match p.AssignAhead() with
        | Some(":=", op) when op <> lvaluesEnd ->
            let lv = (p.LValues op).Head
            expect ":="
            let e = p.Expr()
            EGroup [ SAssign([ lv ], [ e ]); SExpr lv ]
        | _ ->
        let c = p.Binary(min, min)
        let j = pos
        if min > 0 && not (tight pos) then c
        elif accept "?" then
            let a = p.ExprFrom min
            mark j (if accept ":" then ETern(c, a, p.ExprFrom min) else onlyIf c a)
        elif isSym "?{" then err "`?{ }` is gone: write arrows in a block or group, e.g. `(x<0 => -1; x=0 => 0; 1)`, `xs{ >9 => \"big\"; \"small\" }`, `f = { 0 => \"zero\"; \"other\" }`"
        elif accept "?[" then p.MatchFilter c
        else c

    /// `xs ?[ 1, 2; >9; _%2=0 => F; _ => T ]` keeps the elements matching an arm: an arm's values are compared with
    /// the element (an arm starting with a comparison tests it, one mentioning `_` is a condition); `=> v` gives the
    /// arm's verdict (truthiness); `_ => v` decides the rest (default F).
    member p.MatchFilter(subject: Expr) : Expr =
        // an arm that mentions `_` (outside a nested block) is a condition on the element: `_%2=0 => …`
        let bare start e =
            let mutable depth, uses = 0, false
            for t in tokens.[start .. pos - 1] do
                match t.tok with
                | SYM s when s.EndsWith "{" -> depth <- depth + 1
                | SYM "}" -> depth <- depth - 1
                | ID "_" when depth = 0 -> uses <- true
                | _ -> ()
            if uses then e else EBin("=", EVar "_", e)
        let skipTerms () = while peek () = TERM do advance ()
        // every arm's value is tested for truthiness on its own, so arms may give different types
        let truth r = ETern(r, EBool true, EBool false)
        let result () =
            let start = pos
            if isSym "{" then
                advance ()
                let body = p.Block "}"
                match body |> List.filter (function SLine _ -> false | _ -> true) |> List.tryLast with
                | Some(SExpr _) -> truth (EGroup body)
                | _ -> errAt start "a ?[ ] arm's block must end in a value: truthy keeps the element, falsy drops it"
            else
                match p.Stmt() with
                | SExpr e -> truth e
                | _ -> errAt start "a ?[ ] arm must give a value, not a statement: truthy keeps the element, falsy drops it"
        let arms = ResizeArray<Expr list * Expr>()
        let mutable deflt = None
        skipTerms ()
        while not (isSym "]") do
            if deflt.IsSome then err "the default arm `_ => …` must be the last arm"
            if peek () = ID "_" && tokens.[pos + 1].tok = SYM "=>" then
                advance (); advance ()
                deflt <- Some(result ())
            else
                arms.Add(p.Tests bare, (if accept "=>" then result () else EBool true))
            if peek () = TERM then skipTerms ()
            elif not (isSym "]") then err ($"expected '=>', a new arm or ']', found {found ()}")
        expect "]"
        if arms.Count = 0 then err "a match needs at least one arm"
        let chain =
            Seq.foldBack (fun (tests, r) acc -> ETern(List.reduce (fun a b -> EBin("|", a, b)) tests, r, acc))
                arms (defaultArg deflt (EBool false))
        EMatch("filter", subject, chain)

    /// How tightly the operator at pos binds: its level, plus `unspaced` when there is no whitespace on either side.
    /// 0 if it isn't a binary operator. This is the only place where spacing matters for operators.
    member p.Power() =
        match level (peek ()) with
        | 0 -> 0
        | l when tight pos -> l + unspaced
        | l -> l

    /// Operands joined by binary operators that bind at least as tightly as `min`. `floor` is the `min` of the whole
    /// expression: 0, or `unspaced` in the arguments of an unspaced call, which no spaced operator is part of.
    member p.Binary(min: int, floor: int) : Expr =
        p.Climb((if isSym "!" && min % unspaced <= Comparison then p.Not floor else p.Prefix()), min, floor)

    /// Precedence climbing: the rest of `p.Binary` once its first operand is known.
    member p.Climb(left: Expr, min: int, floor: int) : Expr =
        let mutable e = left
        let mutable power = p.Power()
        while power > 0 && power >= min do
            let j, op = pos, peek ()
            advance ()
            let right = p.Binary((if op = SYM "^^" then power else power + 1), floor)
            e <-
                match op with
                | SYM op ->
                    // a section `{=2}` (the lexer inserts `_` at the operator's position) compares; see `compared`
                    let e = mark j (EBin(op, e, right))
                    if j > 0 && insertedAt (j - 1) then compared e else e
                | _ -> EHas(right, e) // `x in xs` is `xs @? x`
            let next = p.Power()
            if next = power && level op = Comparison then
                let name t = match t with SYM s | ID s -> s | _ -> ""
                let op, op2 = name op, name (peek ())
                err $"comparisons don't chain: write a {op} b & b {op2} c, or (a {op} b) {op2} c"
            power <- next
        e

    /// `!` takes a whole comparison whatever the spacing: `!a = b` is `!(a = b)`, but `!a&b` is `(!a)&b`.
    /// `!f` of a function is the negated function `{!f:_}`; `!{..}` negates the block's value.
    member p.Not(floor: int) =
        let j = pos
        expect "!"
        let l = line ()
        let operand =
            if isSym "!" then p.Not floor
            else
                let e = p.Binary(unspaced + Comparison, floor)
                // unspaced logic ends it; a spaced comparison or arithmetic goes on
                if p.Power() < unspaced then p.Climb(e, max floor Comparison, floor) else e
        match operand with
        | EVar f when isSection f ->
            nextId.Value <- nextId.Value + 1
            ECall(negMark + f, [ EBlock(nextId.Value, [], [ SLine l; SExpr(EUn("!", markCall nameMark f [ EVar "_" ])) ]) ])
        | EBlock(id, ps, body) when (match List.tryLast body with Some(SExpr _) -> true | _ -> false) ->
            // "!b": the block must return a bool (no truthiness), checked by the typer
            let (SExpr r) = List.last body in EBlock(id, ps, List.take (body.Length - 1) body @ [ SExpr(EUn("!b", r)) ])
        | x -> mark j (EUn("!", x))

    member p.Prefix() : Expr =
        let j = pos
        if accept "-" then mark j (EUn("-", p.Prefix()))
        elif accept "#" then mark j (EUn("#", p.Prefix()))
        else p.Postfix()

    /// A bucket's test may be a section, like a whole filter (`xs[even, !ws, _]`).
    member p.SectionTest(t: Expr) =
        let l = line ()
        match p.Section [ SLine l; SExpr t ] with
        | [ SLine _; SExpr t ] -> t
        | body -> EGroup body

    /// `xs[stmts; t1, t2, _]`: an element goes to the first bucket whose test it passes (a last `_` takes the rest).
    member p.Buckets(src: Expr, stmts: Stmt list, tests: Expr list) =
        let last = tests.Length - 1
        let index =
            Seq.foldBack (fun (k, t) rest -> if k = last && t = EVar "_" then EInt(int64 k + 1L) else ETern(t, EInt(int64 k + 1L), rest))
                (List.indexed tests) (EInt 0L)
        EIter(IBucket tests.Length, src, stmts @ [ SExpr index ])

    member p.Postfix() =
        let mutable e = p.Primary()
        let mutable go = true
        while go do
            let j = if isSym "." then pos + 1 else pos // a method call is at its name
            match peek () with
            | SYM("m{" | "f[" | "/{" | "\\{" | "${" | "%{" as opener) ->
                advance ()
                let src, body =
                    over e (opener = "${") (fun () ->
                        match opener with
                        | "m{" -> p.MapSection(p.Block "}")
                        | "f[" -> p.SectionBlock "]"
                        | "/{" | "\\{" -> p.Block "}"
                        | _ -> p.SectionBlock "}")
                e <-
                    match opener, body with
                    // `xs[{ body }]`: map with body, drop results that are zero/empty (`xs[{ >4 => _*2 }]`)
                    | "f[", [ SLine l; SExpr(EBlock(_, [], body)) ] when (match List.tryLast body with Some(SExpr(EUn("!b", _))) -> false | _ -> true) ->
                        EIter(IFilter, EIter(IMap, src, [ SLine l; SExpr(ECall("%dropvoid", [ EGroup body ])) ]), [ SLine l; SExpr(EBin("!=", EVar "_", ECall("zero", []))) ])
                    | "f[", _ ->
                        match List.rev body with
                        | SExpr(ECall("%buckets", tests)) :: rest -> p.Buckets(src, List.rev rest, tests)
                        | _ -> EIter(IFilter, src, body)
                    | "m{", _ -> EIter(IMap, src, body)
                    | "/{", _ -> EIter(IFold, src, body)
                    | "\\{", _ -> EIter(IScan, src, body)
                    | "${", _ -> ESort(src, body)
                    | _ -> EOnce(src, body)
            | FOLDOP op -> (advance (); e <- EIterOp(IFold, e, op))
            | SCANOP op -> (advance (); e <- EIterOp(IScan, e, op))
            | SYM "@" -> (advance (); e <- EIndex(e, p.IndexOperand()))
            | SYM "@?" -> (advance (); e <- EHas(e, p.IndexOperand()))
            | SYM "@%" ->
                advance ()
                let i = p.IndexOperand()
                match e with
                | EVar _ -> e <- wrapIndex e i
                | _ ->
                    // evaluate x once: (t = x; t@(i % #t))
                    nextId.Value <- nextId.Value + 1
                    let t = EVar $"wrap%%{nextId.Value}"
                    e <- EGroup [ SAssign([ t ], [ e ]); SExpr(wrapIndex t i) ]
            | SYM "." ->
                advance ()
                match peek () with
                | ID f when f.Length = 2 && f.[0] = '_' && f.[1] >= '1' && f.[1] <= '9' ->
                    advance ()
                    e <- EIndex(e, EInt(int64 f.[1] - int64 '1')) // `t._1` is `t@0`
                | ID f ->
                    advance ()
                    let args = if isSym ":" then p.Args() else []
                    e <- ECall((match stdAliases.TryGetValue f with | true, b -> b | _ -> f), e :: args)
                | t -> err ($"expected a function name after '.', found {describeTok t}")
            | _ -> go <- false
            if go then mark j e |> ignore
        e

    /// `x@i@j` is `(x@i)@j`: an index is a base with optional prefix - or #, maybe a slice range
    /// (`x@-k..x` starts at -k). Slices may be open: `x@..n` from the start, `x@i..` to the end.
    member p.IndexOperand() : Expr =
        let rec start () =
            if accept "-" then EUn("-", start ())
            elif accept "#" then EUn("#", start ())
            else p.Base()
        if accept ".." then ERange(EInt 0L, p.RangeEnd())
        else
            let i = start ()
            if not (accept "..") then i
            else
                match peek () with
                | INT _ | ID _ | SYM("(" | "-" | "#") -> ERange(i, p.RangeEnd())
                | _ -> ERange(i, EInt System.Int64.MaxValue) // slices clamp to the length

    member p.Primary() =
        let e = p.Base()
        if not (accept "..") then e
        else
            let r = ERange(e, p.RangeEnd())
            if isSym ".." then err "ranges don't chain and have no step: for 0,2,4,… write 0..5{_*2} or 0..10[_%2=0]"
            r

    /// `a..n-1` ends at n-1: the end is unspaced + - * / % over atoms, so postfix forms (`{}` `[]` `/+`) still apply to the range.
    member p.RangeEnd() =
        let rec leftAssoc ops next =
            let mutable e = next ()
            while List.exists isSym ops && inRange pos do
                let j = pos
                let (SYM op) = peek ()
                advance ()
                e <- mark j (EBin(op, e, next ()))
            e
        leftAssoc [ "+"; "-" ] (fun () -> leftAssoc [ "*"; "**"; "/"; "%" ] p.Atom)

    /// Range operands: a literal, a name or a parenthesised expression, optionally with prefix - or #.
    member p.Atom() =
        if accept "-" then EUn("-", p.Atom())
        elif accept "#" then EUn("#", p.Atom())
        else
            match peek () with
            | INT _ | ID _ | SYM "(" -> p.Base()
            | t -> err ($"a range end must be a number, a name or (expr), found {describeTok t}")

    member p.Base() : Expr = let at = pos in mark at (p.BaseAt at)

    member p.BaseAt(at: int) : Expr =
        let t = peek ()
        advance ()
        match t with
        | INT v -> EInt v
        | FLOAT v -> EFloat v
        | BOOL v -> EBool v
        | STR [ Lit s ] -> EStr s
        | STR parts ->
            parts
            |> List.map (function
                | Lit s -> EStr s
                | Code(src, l, c) ->
                    let sub = Parser(Array.ofList (Lexer.lex src l c), fnames, shadowed, params, stdAliases, nextId, columns, imports)
                    sub.InterpExpr())
            |> EInterp
        | ID name when isFunc name && isSym ":" -> markCall callMark name (p.Args())
        | ID name when p.IsCall at ->
            ECall(callMark + name, p.Args())
        | ID name when zeroArity.Contains name && isFunc name -> ECall(nameMark + name, [])
        | ID name -> EVar name
        | SYM "(" when p.GroupAhead() -> EGroup(p.Block ")")
        | SYM "(" ->
            let e = p.Expr()
            if accept "," then
                let items = ResizeArray [ e ]
                items.Add(p.Expr())
                while accept "," do items.Add(p.Expr())
                expect ")"
                ETuple(List.ofSeq items)
            else
                expect ")"
                compared e
        | SYM "[" ->
            if accept "->" then (expect "]"; EMapLit [])
            elif accept "]" then EArr []
            else
                let first = p.Expr()
                if accept "->" then
                    let pairs = ResizeArray [ first, p.Expr() ]
                    while accept "," do
                        let k = p.Expr()
                        expect "->"
                        pairs.Add(k, p.Expr())
                    expect "]"
                    EMapLit(List.ofSeq pairs)
                else
                    let items = ResizeArray [ first ]
                    while accept "," do items.Add(p.Expr())
                    expect "]"
                    EArr(List.ofSeq items)
        | SYM("%[" | "Q[" | "PQ[" | "BT[" as s) ->
            let items = if isSym "]" then [] else p.ExprList 0
            expect "]"
            ECollLit((if s = "%[" then "set" else s.TrimEnd '['), items)
        | SYM "?{" -> errAt at "`?{ }` is gone: write arrows in a block or group, e.g. `(x<0 => -1; x=0 => 0; 1)`, `xs{ >9 => \"big\"; \"small\" }`, `f = { 0 => \"zero\"; \"other\" }`"
        | SYM "{" ->
            nextId.Value <- nextId.Value + 1
            let id = nextId.Value
            EBlock(id, [], p.SectionBlock "}")
        | SYM "=" when at > 0 && tokens.[at - 1].tok = SYM "=" -> errAt at "'==' is not an operator: '=' compares"
        | SYM "=" when at > 0 && tokens.[at - 1].tok = SYM "!=" -> errAt at "'!==' is not an operator: '!=' compares"
        | SYM ">" when at > 0 && tokens.[at - 1].tok = SYM "<" -> errAt (at - 1) "'<>' is not an operator: write != for not-equal"
        | SYM("&" | "|" as s) when at > 0 && tokens.[at - 1].tok = SYM s -> errAt (at - 1) $"'{s}{s}' is not an operator: write {s}"
        | t -> errAt at ($"expected an expression, found {describeTok t}")

    /// The first token at this bracket's top level that is `target` or ends the statement (a TERM, the bracket's closer, EOF).
    member p.Scan(target: Tok option) =
        let rec go j depth =
            match tokens.[j].tok with
            | EOF -> j
            | t when depth = 0 && (t = TERM || Some t = target) -> j
            | SYM s when opensBracket s -> go (j + 1) (depth + 1)
            | SYM(")" | "]" | "}") -> if depth = 0 then j else go (j + 1) (depth - 1)
            | _ -> go (j + 1) depth
        go pos 0

    /// Does `target` occur at this bracket's top level before the statement (or the bracket) ends?
    member p.Ahead(target: Tok) = tokens.[p.Scan(Some target)].tok = target

    /// Is the statement starting here the last one before `closer`?
    member p.LastBefore(closer: Tok) =
        let mutable j = p.Scan None
        while tokens.[j].tok = TERM do j <- j + 1
        tokens.[j].tok = closer

    /// After `(`: a `;` or an arrow at this paren's top level makes it a statement group `(s1; s2; value)`, `(c => a; b)`.
    member p.GroupAhead() = p.Ahead TERM || p.Ahead(SYM "=>")

    /// A string pattern's texts around its holes (one more than holes), and per hole its name and its piece's
    /// conversion: the code after the name, applied to the piece (`{n:int}` = `piece.int`, `{bs/","}` = `piece/","`).
    member p.StrPattern(parts: Part list, at: int) =
        let lits, holes = ResizeArray [ "" ], ResizeArray()
        for part in parts do
            match part with
            | Lit s -> lits.[lits.Count - 1] <- lits.[lits.Count - 1] + s
            | Code(src, l, c) ->
                if holes.Count > 0 && lits.[lits.Count - 1] = "" then errAt at "a string pattern needs text between two holes"
                let name, rest, off = (hole src).Value
                if name <> "_" && not (assignable name) then errAt at $"can't assign to '{name}' in a string pattern"
                let conv =
                    if rest.Trim() = "" then id
                    else
                        nextId.Value <- nextId.Value + 1
                        let tmp = $"piece'{nextId.Value}"
                        let gap, rest = System.Char.IsWhiteSpace rest.[0], rest.TrimStart()
                        let rest = if rest.StartsWith ":" then "." + rest.Substring 1 else rest // `{n:int}` = `piece.int`
                        let toks = { tok = ID tmp; line = l; col = c; gap = false } :: (match Lexer.lex rest l (c + off) with t :: ts -> { t with gap = gap } :: ts | [] -> [])
                        let e = Parser(Array.ofList toks, fnames, shadowed, params, stdAliases, nextId, columns, imports).InterpExpr()
                        fun piece -> EGroup [ SAssign([ EVar tmp ], [ piece ]); SExpr e ]
                holes.Add((name, conv))
                lits.Add ""
        List.ofSeq lits, List.ofSeq holes

    member p.InterpExpr() =
        let e = p.Expr()
        while peek () = TERM do advance ()
        if peek () <> EOF then err ($"expected '}}' to end the interpolation, found {describeTok (peek ())}")
        e

/// Parses a file's tokens; `path` anchors relative imports.
let parse (tokens: Token list) (path: string) : Stmt list =
    let path = System.IO.Path.GetFullPath path
    let imports = { dir = System.IO.Path.GetDirectoryName path; seen = HashSet [ path ] }
    imported.Value.Clear()
    Parser(Array.ofList tokens, HashSet<string>(), HashSet<string>(), HashSet<string>(), Dictionary(), ref 0, ref { declared = Map.empty; here = Set.empty }, imports).Program()
