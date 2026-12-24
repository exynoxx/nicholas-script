/// Stage 3: surface AST -> core. Removes all syntax sugar that does not need types.
module Desugar

open Ast
open Core
open System.Collections.Generic

let mutable private counter = 0
let mutable private line = 0 // of the statement being desugared, for errors
let fresh (prefix: string) =
    counter <- counter + 1
    $"{prefix}%%{counter}"
/// An id for a block the compiler makes (the parser's ids count up from 1).
let freshId () =
    counter <- counter + 1
    1_000_000_000 + counter

/// Block id -> how many arguments it takes: the highest `_k` its body reads (nested blocks have their own).
let arity = System.Collections.Generic.Dictionary<int, int>()
/// Blocks whose body names `_1 _2 …` (not just `_`): given one tuple by a stdlib callback, they destructure it.
let namesParts = System.Collections.Generic.HashSet<int>()

let rec private arityE (e: E) : int =
    match e.k with
    | Var n when n.Length > 1 && n.[0] = '_' && Seq.forall System.Char.IsDigit n.[1..] -> int n.[1..]
    | Arr xs | Call(_, xs) -> xs |> List.map arityE |> List.fold max 0
    | Bin(_, a, b) | Index(a, b) -> max (arityE a) (arityE b)
    | If(c, a, b) -> max (arityE c) (max (arityE a) (arityE b))
    | Iter it -> max (arityE it.src) (arityS it.body)
    | Seq(ss, x) -> max (arityS ss) (arityE x)
    | MatchOn(s, _, arms, _) -> max (arityE s) (arityE arms)
    | Conv x -> arityE x
    | _ -> 0

and private arityS (ss: S list) =
    ss
    |> List.map (function
        | Assign(_, e) | Do e -> arityE e
        | SetIdx(x, i, v) -> max (arityE x) (max (arityE i) (arityE v))
        | While(c, body) -> max (arityE c) (arityS body)
        | Line _ -> 0)
    |> List.fold max 0

/// `x'` state of the innermost loop being desugared: x -> [x' ; x''; ...] (variables `prev'^n`), and where their
/// zero initialisations go (before the statement holding the loop, so fused chains stay plain `Iter`s).
type private Prev = { chains: System.Collections.Generic.Dictionary<string, ResizeArray<string>>; inits: ResizeArray<S> }
/// The initialisations collected for the statement being desugared.
let mutable private inits = ResizeArray<S>()
let mutable private loop: Prev option = None
/// `prev'^n` -> the variable it trails, so the typer can give it that type before the shift assigns it.
let prevOf = System.Collections.Generic.Dictionary<string, string>()
let private newLoop () = { chains = System.Collections.Generic.Dictionary(); inits = inits }

/// The variable holding u as it was k iterations ago in the innermost loop.
let private prevVar (shown: string) (u: string) (k: int) =
    match loop with
    | None -> fail line $"'{shown}' (previous iteration) needs an enclosing loop: a block over a collection or a ~{{ loop"
    | Some p ->
        let ch = match p.chains.TryGetValue u with | true, c -> c | _ -> (let c = ResizeArray() in p.chains.[u] <- c; c)
        while ch.Count < k do
            counter <- counter + 1
            let v = $"prev'^{counter}" // not a temp (no `%`): it owns its value like a user variable
            prevOf.[v] <- (if ch.Count = 0 then u else ch.[ch.Count - 1])
            ch.Add v
            p.inits.Add(Assign(v, mk (Call("zero", []))))
        ch.[k - 1]

/// End of an iteration: shift every chain by one (`x'' = x'; x' = x`).
let private shifts (p: Prev) =
    [ for KeyValue(u, ch) in p.chains do
          for i in ch.Count - 1 .. -1 .. 1 -> Assign(ch.[i], mk (Var ch.[i - 1]))
          yield Assign(ch.[0], mk (Var u)) ]

/// Every column declared -> the variable and all its columns, for the typer's hint when one is used where it is unknown.
let columnDecls = Dictionary<string, string * string list>()

/// Column `part` (of `count`) of a block's element. `sorted` is the declared variable when `${}` sorted it: if that is a
/// map, the elements are its (key, value) pairs and the columns are the value's parts. `isParam`: a parameter has the same name.
type private Column = { el: string; part: int; count: int; sorted: string option; isParam: bool }
/// What a name stands for in a block.
type private Binding =
    | Name of core: string * isParam: bool
    | Part of Column

type private Env = Map<string, Binding>
let private local v = Name(v, false)
/// The core variable n stands for: itself unless env renames it.
let private varOf (env: Env) n = match env.TryFind n with Some(Name(v, _)) -> v | _ -> n
/// The environment of a block over src, whose element is env's `_`.
let private withColumns src (env: Env) : Env =
    match src with
    | EColumns(_, cols, sorted) ->
        let el, sorted = varOf env "_", Option.map (varOf env) sorted
        cols |> List.indexed |> List.filter (snd >> (<>) "_")
        |> List.fold (fun (m: Env) (k, c) ->
            let isParam = match env.TryFind c with Some(Name(_, p)) -> p | Some(Part o) -> o.isParam | None -> false
            m.Add(c, Part { el = el; part = k; count = cols.Length; sorted = sorted; isParam = isParam })) env
    | _ -> env
let private clash n = $"'{n}' is both a column and a parameter here: rename one of them"

/// `env` renames the implicit names `_ @ $` to the variables of the innermost block, and holds the columns of the enclosing blocks.
/// The core node keeps the source position of the AST node, for typer errors.
let rec private expr (env: Env) (e: Expr) : E =
    let c = exprAt env e
    posOf e |> Option.iter (setPos c)
    c

and private exprAt (env: Env) (e: Expr) : E =
    let ex = expr env
    let call f args = mk (Call(f, List.map ex args))
    match e with
    | EInt v -> mk (Int v)
    | EFloat v -> mk (Float v)
    | EStr s -> mk (Str s)
    | EBool b -> mk (Bool b)
    | EInterp parts ->
        let parts = List.map ex parts
        let first = match parts.Head.k with Str _ -> parts.Head | _ -> mk (Bin("+", mk (Str ""), parts.Head))
        parts.Tail |> List.fold (fun acc p -> mk (Bin("+", acc, p))) first
    | EVar n when n.EndsWith "'" ->
        let b = n.TrimEnd '\''
        match (ex (EVar b)).k with
        | Var u -> mk (Var(prevVar n u (n.Length - b.Length)))
        | Index({ k = Var u }, i) -> mk (Index(mk (Var(prevVar n u (n.Length - b.Length))), i)) // `_1'` in an iter block
        | Call("%column", { k = Var u } :: k) -> mk (Call("%column", mk (Var(prevVar n u (n.Length - b.Length))) :: k))
        | _ -> fail line $"'{n}': ' (previous iteration) only follows a variable name"
    | EVar n when n.Length > 1 && n.[0] = '_' && n.[1] = '0' -> fail line $"'{n}' is not a name: block arguments and element parts count from _1"
    | EVar n when n.Length > 1 && n.[0] = '_' && env.ContainsKey "_#" -> // `_1 _2` in an iter block: element parts
        mk (Index(mk (Var(varOf env "_#")), mk (Int(int64 n.[1..] - 1L))))
    // `i` in an iter block is its index unless a variable `i` exists: the typer picks (`i|` ix i)
    | EVar "i" when not (env.ContainsKey "i") && env.ContainsKey "@" -> mk (Call("i|", [ mk (Var(varOf env "@")); mk (Var "i") ]))
    | EVar n when n.Length > 1 && n.[0] = '_' && Seq.forall System.Char.IsDigit n.[1..] && env.ContainsKey "_blk" ->
        namesParts.Add(int (varOf env "_blk")) |> ignore
        mk (Var n)
    | EVar n ->
        match env.TryFind n with
        | Some(Part c) when c.isParam -> (let l, col = defaultArg (posOf e) (line, 0) in failAt l col (clash n))
        | Some(Part c) -> mk (Call("%column", [ mk (Var c.el); mk (Int(int64 c.part)); mk (Int(int64 c.count)) ] @ [ for v in Option.toList c.sorted -> mk (Var v) ]))
        | _ -> mk (Var(varOf env n))
    | EColumns(x, _, _) -> ex x
    | EArr xs -> mk (Arr(List.map ex xs))
    | ETuple xs -> call "tuple" xs
    | EBin("**", EArr [ x ], n) -> call "repeat" [ x; n ] // [x]**n: n copies of x; other arrays are repeated in Typer.typeBin
    | EMapLit ps -> mk (Call("mapof", [ mk (Arr(ps |> List.map (fst >> ex))); mk (Arr(ps |> List.map (snd >> ex))) ]))
    | ECollLit(kind, xs) -> mk (Call(kind, [ mk (Arr(List.map ex xs)) ]))
    | ERange(a, b) -> call "range" [ a; b ]
    | EBin(op, a, b) -> mk (Bin(op, ex a, ex b))
    | EUn("??", x) -> mk (If(call "try" [], mk (Seq([ Do(ex x) ], call "untry" [])), mk (Int 0L)))
    | EUn(op, x) -> call (match op with "-" -> "neg" | "!" -> "not" | "!b" -> "notbool" | _ -> "len") [ x ]
    | ETern(c, a, b) -> mk (If(ex c, ex a, ex b))
    | ECall(f, _) when f = callMark + "ret" -> fail line "ret: only as a statement of a block, `ret: v` or `cond ? ret: v`"
    | ECall(f, args) when f.StartsWith callMark || f.StartsWith nameMark || f.StartsWith negMark -> // a block param may shadow the function
        let n = f.Substring 1
        call (f.Substring(0, 1) + varOf env n) args
    | ECall(f, args) -> call f args
    | EIndex(x, ERange(a, b)) -> call "slice" [ x; a; b ]
    | EIndex(x, i) -> mk (Index(ex x, ex i))
    | EHas(x, k) -> call "has" [ x; k ]
    | EIter(kind, src, body) -> iter (ownsI body env) kind (ex src) (fun env' -> block (withColumns src env') body)
    | ESort(src, body) ->
        // x{(key, @, _)}.sort{_3}: the index breaks ties, so equal keys keep their order; a map sorts its (k,v) pairs
        let keyed =
            iter (ownsI body env) IMap (mk (Call("entries", [ ex src ]))) (fun env' ->
                let ss = block (withColumns src env') body
                let last = ss |> List.findIndexBack (function Do _ -> true | _ -> false)
                ss |> List.mapi (fun j s ->
                    match s with
                    | Do key when j = last -> Do(mk (Call("tuple", [ key; mk (Var(varOf env' "@")); mk (Var(varOf env' "_")) ])))
                    | s -> s))
        iter env IMap (mk (Call("sort", [ keyed ]))) (fun env' -> [ Do(mk (Index(mk (Var(varOf env' "_")), mk (Int 2L)))) ])
    | EOnce(src, body) ->
        // seen = %[]; src[_ in seen ? false : (seen += _; true)]{body}: pushes onto a queue source are visited too (BFS)
        let seen = fresh "seen"
        let v n = mk (Var n)
        let fresh1 =
            iter env IFilter (ex src) (fun e ->
                let x = v (varOf e "_")
                [ Do(mk (If(mk (Call("has", [ v seen; x ])), mk (Bool false),
                            mk (Seq([ Assign(seen, mk (Bin("+", v seen, x))) ], mk (Bool true)))))) ])
        let once = iter (ownsI body env) IMap fresh1 (fun env' -> block (withColumns src env') body)
        mk (Seq([ Assign(seen, mk (Call("set", [ mk (Arr []) ]))) ], once))
    | EIterOp(kind, src, op) ->
        iter env kind (ex src) (fun (env': Env) ->
            let acc, el = mk (Var(varOf env' "$")), mk (Var(varOf env' "_"))
            let body =
                match op with
                | ">" -> If(mk (Bin(">", acc, el)), acc, el)
                | "<" -> If(mk (Bin("<", acc, el)), acc, el)
                | op -> Bin(op, acc, el)
            [ Do(mk body) ])
    | EBlock(id, ps, body) ->
        // implicit names belong to the innermost block; named params of enclosing blocks stay visible.
        // A param is a fresh local copied from its `_i`, so assigning it never touches an outer variable.
        let outer = env |> Map.filter (fun k _ -> not (k.StartsWith "_" || k = "@" || k = "$"))
        let env' = List.concat ps |> List.filter ((<>) "_") |> List.fold (fun (m: Env) p -> m.Add(p, Name($"{p}'{id}", true))) (outer.Add("_", local "_1").Add("_blk", local (string id)))
        let bind =
            ps |> List.mapi (fun i group ->
                let arg = mk (Var $"_{i + 1}")
                match group with
                | [ p ] -> [ Assign($"{p}'{id}", arg) ]
                | _ ->
                    group |> List.indexed |> List.filter (snd >> (<>) "_")
                    |> List.map (fun (k, p) -> Assign($"{p}'{id}", mk (Index(arg, mk (Int(int64 k)))))))
            |> List.concat
        let saved = loop
        loop <- None // a block's body is its own: `x'` there needs a loop inside it
        let body = bind @ block env' body
        loop <- saved
        arity.[id] <- arityS body
        mk (Fn(id, body))
    | EMatch(kind, x, arms) ->
        let t = fresh "_"
        let saved = loop
        loop <- None // the arms run per element, but outside the loop's `x'` shifts
        let arms = expr (env.Add("_", local t).Add("_#", local t)) arms
        loop <- saved
        mk (MatchOn(ex x, t, arms, (kind = "filter")))
    | EGroup body ->
        match List.rev (block env body) with
        | Do last :: rest -> mk (Seq(List.rev rest, last))
        | _ -> fail line "empty group: ( ) needs a value"

/// A block assigning `i` keeps it a variable, not the index (a parameter or column `i` already is not).
and private ownsI body (env: Env) =
    let isI lv = lv = EVar "i"
    if not (env.ContainsKey "i") && body |> List.exists (function SAssign(lvs, _) -> List.exists isI lvs | SCompound(_, lv, _) -> isI lv | _ -> false)
    then env.Add("i", local "i") else env

and private iter env kind src (mkBody: Env -> S list) =
    let el, ix, acc = fresh "_", fresh "@", fresh "$"
    let env' = env.Add("_", local el).Add("_#", local el).Add("@", local ix).Add("$", local acc)
    let saved, p = loop, newLoop ()
    loop <- Some p
    let body = mkBody env'
    loop <- saved
    mk (Iter { kind = kind; src = src; el = el; ix = ix; acc = acc; body = body; post = shifts p })

/// `cond ? ret: v` leaves the block with v: the statements after it become the else branch.
/// `ret: v` alone ends the block with v.
and private guards (body: Stmt list) =
    let ret = callMark + "ret"
    let value vs = match vs with [ v ] -> v | vs -> ETuple vs
    match body with
    | SExpr(ETern(c, EGroup [ SExpr(ECall(r, vs)); SExpr(ECall("%void", [])) ], ECall("%void", [])) as t) :: rest when r = ret ->
        let e =
            if rest |> List.forall (function SLine _ -> true | _ -> false) then ETern(c, EGroup [ SExpr(value vs); SExpr(EInt 0L) ], EInt 0L)
            else ETern(c, value vs, EGroup(guards rest))
        posOf t |> Option.iter (setPos e)
        [ SExpr e ]
    // bare `ret` (no value): skip the rest of the block, whose value is then 0 (`@ > d@_ ? ret` in a draining queue loop)
    | SExpr(ETern(c, EGroup [ SExpr(EVar "ret"); SExpr(ECall("%void", [])) ], ECall("%void", [])) as t) :: rest ->
        let e = ETern(c, EInt 0L, EGroup(guards rest @ [ SExpr(EInt 0L) ]))
        posOf t |> Option.iter (setPos e)
        [ SExpr e ]
    | SExpr(EVar "ret") :: _ -> [ SExpr(EInt 0L) ]
    | SExpr(ECall(r, vs)) :: _ when r = ret -> [ SExpr(value vs) ]
    | s :: rest -> s :: guards rest
    | [] -> []

/// A block's value is its last statement; make sure that statement is a `Do`.
and private block env body =
    let ss = stmts env (guards body)
    match ss |> List.filter (function Line _ -> false | _ -> true) |> List.tryLast with
    | Some(Do _) -> ss
    | Some(Assign(x, _)) -> ss @ [ Do(mk (Var x)) ]
    | _ -> ss @ [ Do(mk (Call("%void", []))) ] // ends in a statement: no value

and private stmts env (body: Stmt list) : S list = body |> List.collect (stmt env)

and private stmt env (s: Stmt) : S list =
    let saved = inits
    inits <- ResizeArray()
    let ss = stmt1 env s
    let pre = List.ofSeq inits
    inits <- saved
    pre @ ss

and private stmt1 env (s: Stmt) : S list =
    let ex = expr env
    // a value that may run user code (which can reassign x) is computed before `x@i` is located
    let rec plain (e: E) =
        match e.k with
        | Int _ | Float _ | Str _ | Bool _ | Var _ | Call("zero", []) -> true
        | Bin(_, a, b) | Index(a, b) -> plain a && plain b
        | _ -> false
    let rec root lv = match lv with EIndex(x, _) -> root x | EVar n when n.EndsWith "'" -> Some n | _ -> None
    let assign lv (value: E) =
        match lv with
        | _ when (root lv).IsSome -> fail line $"cannot assign to '{(root lv).Value}': a previous-iteration value is read-only"
        | EVar n ->
            match env.TryFind n with
            | Some(Part c) -> fail line (if c.isParam then clash n else $"cannot assign to '{n}': it names a column here")
            | _ -> [ Assign(varOf env n, value) ]
        | EIndex(x, i) when plain value -> [ SetIdx(ex x, ex i, value) ]
        | EIndex(x, i) ->
            let t = fresh "t"
            [ Assign(t, value); SetIdx(ex x, ex i, mk (Var t)) ]
        | _ -> fail line "cannot assign to this expression"
    match s with
    | SLine n -> (line <- n; [ Line n ])
    | SExpr e -> [ Do(ex e) ]
    | SWhile(c, body) ->
        let n0 = inits.Count
        let c = ex c
        let condInits = List.ofSeq inits |> List.skip n0 // loops in the condition restart on every test
        let saved, p = loop, newLoop ()
        loop <- Some p
        let body = stmts env body
        loop <- saved
        [ While(c, body @ shifts p @ condInits) ]
    | SAssign([ lv ], [ e ]) -> assign lv (ex e)
    | SColumns(x, cs, e) ->
        for c in cs do if c <> "_" then columnDecls.[c] <- (x, cs)
        // first, so that the assignment stays the last statement: a block ending in it gives its value
        Do(mk (Call("%columns", [ for c in cs -> mk (Str c) ]))) :: assign (EVar x) (ex e) // see Typer.undefined
    | SAssign(lvs, [ e ]) ->
        match e with
        | EIter(IBucket n, _, _) when n <> lvs.Length -> fail line $"{lvs.Length} names on the left but the filter has {n} buckets"
        | _ -> ()
        // the typer checks the value has as many parts as there are names
        let t, value = fresh "t", mk (Call("destructure", [ ex e; mk (Int(int64 lvs.Length)) ]))
        posOf e |> Option.iter (setPos value)
        Assign(t, value) ::(lvs |> List.mapi (fun i lv -> assign lv (mk (Index(mk (Var t), mk (Int(int64 i)))))) |> List.concat)
    | SAssign(lvs, es) when lvs.Length = es.Length ->
        let temps = es |> List.map (fun _ -> fresh "t")
        List.map2 (fun t e -> Assign(t, ex e)) temps es
        @ List.concat (List.map2 (fun lv t -> assign lv (mk (Var t))) lvs temps)
    | SAssign(lvs, es) -> fail line $"{lvs.Length} names on the left but {es.Length} values on the right"
    | SCompound("??", EIndex(x, k), v)
    | SCompound("??", x, ETuple [ k; v ]) ->
        // `m@k ??= v`, `m ??= (k, v)`: inserts v only when k is missing; v is not evaluated when k is present
        let m, kv = fresh "m", fresh "k"
        [ Assign(m, ex x)
          Assign(kv, ex k)
          Do(mk (If(mk (Call("has", [ mk (Var m); mk (Var kv) ])), mk (Int 0L), mk (Seq([ SetIdx(mk (Var m), mk (Var kv), ex v) ], mk (Int 0L)))))) ]
    | SCompound("??", _, _) -> fail line "??= inserts into a map: m@k ??= v or m ??= (k, v)"
    | SCompound(op, lv, e) ->
        // `ok |= x@i > 3`: the right side is a query by itself (Unknowns.fs), ok isn't part of its test
        let v = ex e
        assign lv (mk (Bin(op, ex lv, (if isTest v then mk (Call("%query", [ v ])) else v))))

/// Debug mode: after every assignment to a user variable, `println:"line: x = "+x`.
let rec private debugE (e: E) : E =
    let d = debugE
    let k =
        match e.k with
        | Arr xs -> Arr(List.map d xs)
        | Bin(op, a, b) -> Bin(op, d a, d b)
        | If(c, a, b) -> If(d c, d a, d b)
        | Call(f, args) -> Call(f, List.map d args)
        | Index(x, i) -> Index(d x, d i)
        | Iter it -> Iter { it with src = d it.src; body = debugSS it.body }
        | Fn(id, body) -> Fn(id, debugSS body)
        | Conv x -> Conv(d x)
        | Seq(ss, x) -> Seq(debugSS ss, d x)
        | MatchOn(s, t, arms, f) -> MatchOn(d s, t, d arms, f)
        | k -> k
    { e with k = k }

and private debugSS (ss: S list) : S list =
    // a block's parameter copies come before its first line marker
    let mutable line = ss |> List.tryPick (function Line n -> Some n | _ -> None) |> Option.defaultValue 0
    // a named parameter `n` is renamed `n'<block id>`
    let user (n: string) = match n.IndexOf '\'' with -1 -> n | k -> n.Substring(0, k)
    // the typer drops it for a block (`f = memo:{..}` too)
    let show n = [ Do(mk (Call("debug", [ mk (Str $"{showLine line}: {user n} = "); mk (Var n) ]))) ]
    ss |> List.collect (fun s ->
        match s with
        | Line n -> (line <- n; [ s ])
        | Assign(n, e) -> Assign(n, debugE e) :: (if n.Contains '%' || n.StartsWith "prev'^" then [] else show n)
        | SetIdx(x, i, v) -> SetIdx(debugE x, debugE i, debugE v) :: (match x.k with Var n when not (n.Contains '%') -> show n | _ -> [])
        | While(c, body) -> [ While(debugE c, debugSS body) ]
        | Do e -> [ Do(debugE e) ])

let mutable debug = false

/// e with kind k, keeping e's source position (for error columns).
let rebuild (e: E) (k: K) =
    let r = { e with k = k }
    posOf e |> Option.iter (setPos r)
    r

/// e with f on each direct subexpression and fs on each nested statement list.
let mapE (f: E -> E) (fs: S list -> S list) (e: E) : E =
    let k =
        match e.k with
        | Arr xs -> Arr(List.map f xs)
        | Bin(op, a, b) -> Bin(op, f a, f b)
        | If(c, a, b) -> If(f c, f a, f b)
        | Call(g, xs) -> Call(g, List.map f xs)
        | Index(x, i) -> Index(f x, f i)
        | Iter it -> Iter { it with src = f it.src; body = fs it.body; post = fs it.post }
        | Fn(id, body) -> Fn(id, fs body)
        | Conv x -> Conv(f x)
        | Seq(ss, x) -> Seq(fs ss, f x)
        | MatchOn(s, t, arms, b) -> MatchOn(f s, t, f arms, b)
        | k -> k
    rebuild e k

let mapS (f: E -> E) (fs: S list -> S list) (s: S) : S =
    match s with
    | Assign(n, e) -> Assign(n, f e)
    | SetIdx(x, i, v) -> SetIdx(f x, f i, f v)
    | While(c, body) -> While(f c, fs body)
    | Do e -> Do(f e)
    | Line _ -> s

/// Every variable e reads, blocks included (`i` in an iteration block is the block's index, not a variable).
let reads (e: E) : string list =
    let found = ResizeArray<string>()
    let rec go (e: E) =
        match e.k with
        | Var n -> found.Add n; e
        | Call("i|", _) -> e
        | _ -> mapE go (List.map goS) e
    and goS s = mapS go (List.map goS) s
    go e |> ignore
    List.ofSeq found

let isLetter (n: string) = n.Length = 1 && System.Char.IsLetter n.[0]

/// `a = lo..hi` never builds the array when `a` is assigned once and only iterated (`a{…}`, `#a[…]`, `a/+`) or counted (`#a`):
/// the bounds go to temps and each `a` source becomes the range again, which Lower loops over as a counter.
let private inlineRanges (prog: S list) : S list =
    let assigns = Dictionary<string, int>()
    let used = HashSet<string>() // `a` seen anywhere but as an iteration source
    let ranges = HashSet<string>()
    let rec scanE (e: E) =
        match e.k with
        | Var n -> used.Add n |> ignore; e
        | Iter({ src = { k = Var _ } } as it) -> mapE scanE scanSS { e with k = Iter { it with src = mk (Int 0L) } } |> ignore; e
        | Call("len", [ { k = Var _ } ]) -> e
        | _ -> mapE scanE scanSS e
    and scanSS ss =
        for s in ss do
            match s with
            | Assign(n, e) ->
                assigns.[n] <- (match assigns.TryGetValue n with | true, c -> c + 1 | _ -> 1)
                match e.k with Call("range", [ _; _ ]) -> ranges.Add n |> ignore | _ -> ()
            | _ -> ()
            mapS scanE scanSS s |> ignore
        ss
    scanSS prog |> ignore
    let bounds = Dictionary<string, string * string>()
    for n in ranges do
        if assigns.[n] = 1 && not (used.Contains n) then bounds.[n] <- (fresh (n + "lo"), fresh (n + "hi"))
    if bounds.Count = 0 then prog
    else
    let rec rwE (e: E) =
        match e.k with
        | Iter({ src = { k = Var n } } as it) when bounds.ContainsKey n ->
            let lo, hi = bounds.[n]
            let src = mk (Call("range", [ mk (Var lo); mk (Var hi) ]))
            mapE rwE rwSS (rebuild e (Iter { it with src = src }))
        | Call("len", [ { k = Var n } ]) when bounds.ContainsKey n ->
            let lo, hi = bounds.[n]
            rebuild e (Call("len", [ mk (Call("range", [ mk (Var lo); mk (Var hi) ])) ]))
        | _ -> mapE rwE rwSS e
    and rwSS ss =
        ss |> List.collect (fun s ->
            match s with
            | Assign(n, { k = Call("range", [ a; b ]) }) when bounds.ContainsKey n ->
                let lo, hi = bounds.[n]
                [ Assign(lo, rwE a); Assign(hi, rwE b) ]
            | _ -> [ mapS rwE rwSS s ])
    rwSS prog

/// Calls fe on every expression and fs on every statement nested in ss / e.
let rec visitSS (fe: E -> unit) (fs: S -> unit) (ss: S list) =
    for s in ss do
        fs s
        mapS (visitE fe fs) (fun b -> visitSS fe fs b; b) s |> ignore
and visitE fe fs (e: E) : E =
    fe e
    mapE (visitE fe fs) (fun b -> visitSS fe fs b; b) e

let private impure = set [ "print"; "println"; "read"; "lines"; "write"; "spawn"; "pop"; "btadd"; "btdel"; "keep"; "memo"; "once"; "ret" ]

/// `a = chain; …; s` where `a` (an iteration: `0..n[…]`, `xs{…}`) is assigned once and used once, in a later
/// statement s of the same list, outside any loop or block of s: the chain moves into s, so its consumer decides whether an array
/// is ever built (`#a`, `a{…}.set`, `a/+` fuse into one loop). Applied left to right, `a = …; b = a{…}; c = #b` all fuse.
/// Only for a side-effect-free chain whose inputs neither s nor the statements before it change.
let private fuseChains (prog: S list) : S list =
    let assigns, uses = Dictionary<string, int>(), Dictionary<string, int>()
    let bump (d: Dictionary<string, int>) n = d.[n] <- (match d.TryGetValue n with | true, c -> c + 1 | _ -> 1)
    let inFns = HashSet<string>() // assigned inside some block: a user call may change them
    let target s = match s with Assign(n, _) | SetIdx({ k = Var n }, _, _) -> Some n | _ -> None
    visitSS
        (fun e ->
            match e.k with
            | Var n -> bump uses n
            | Fn(_, body) -> visitSS ignore (fun s -> target s |> Option.iter (inFns.Add >> ignore)) body
            | _ -> ())
        (function Assign(n, _) -> bump assigns n | _ -> ()) prog
    let user (f: string) = "'?!".Contains f.[0] && assigns.ContainsKey(f.Substring 1)
    let pureCall (f: string) =
        if "'?!".Contains f.[0] then
            let g = f.Substring 1
            Parser.builtins.Contains g && not (impure.Contains g) && not (assigns.ContainsKey g)
        else f <> "debug"
    let local (n: string) = n.Contains '%' || n.Contains '\''
    let pureE (e: E) =
        let mutable ok = true
        visitE (fun x -> match x.k with Call(f, _) when not (pureCall f) -> ok <- false | _ -> ())
               (fun s -> match target s with Some n when not (local n) -> ok <- false | _ -> ()) e |> ignore
        ok
    let freeVars (e: E) =
        let vs = HashSet<string>()
        visitE (fun x -> match x.k with Var n -> vs.Add n |> ignore | _ -> ()) ignore e |> ignore
        vs
    // s may run before its use of the chain: it must not change what the chain reads
    let safe (s: S) (fv: HashSet<string>) =
        let mutable ok = true
        let calls = fv.Overlaps inFns
        visitSS (fun x ->
                    match x.k with
                    | Call(f, _) when user f && calls -> ok <- false
                    | Call(f, args) when not (pureCall f) && args |> List.exists (fun a -> fv.Overlaps(freeVars a)) -> ok <- false
                    | _ -> ())
                (fun s -> match target s with Some n when fv.Contains n -> ok <- false | _ -> ()) [ s ]
        ok
    // does an index in e read a letter? Then e may be a query (Unknowns.fs; only the typer knows), which becomes a loop
    let ranges (e: E) =
        let mutable found = false
        visitE (fun x -> match x.k with Index(_, i) when reads i |> List.exists isLetter -> found <- true | _ -> ()) ignore e |> ignore
        found
    // replaces the one `a` in s if it is evaluated once (not in a loop body, a block or match arms) and not
    // written through (`a@0 = 5` must not write into the chain's source)
    let subst (a: string) (chain: E) (s: S) =
        let mutable did = false
        let rec e (x: E) =
            match x.k with
            | Var n when n = a -> did <- true; chain
            | Iter it -> rebuild x (Iter { it with src = e it.src })
            | MatchOn(sub, t, arms, f) -> rebuild x (MatchOn(e sub, t, arms, f))
            | Fn _ -> x
            | _ when isTest x && ranges x -> x
            | _ -> mapE e ss x
        and st s =
            match s with
            | While _ -> s
            | SetIdx(x, i, v) -> SetIdx(x, e i, e v)
            | _ -> mapS e ss s
        and ss b = List.map st b
        let s = st s
        if did then Some s else None
    let rec fuseSS (ss: S list) : S list =
        let arr = ResizeArray(ss |> List.map (mapS fuseE fuseSS))
        let mutable i = 0
        while i < arr.Count do
            match arr.[i] with
            | Assign(a, ({ k = Iter _ } as chain)) when assigns.[a] = 1 && uses.GetValueOrDefault a = 1 && pureE chain ->
                // the consumer: the later statement using `a`; it and every statement before it must be safe
                let mentions s = (freeVars (mk (Seq([ s ], mk (Int 0L))))).Contains a
                let fv = freeVars chain
                match seq { i + 1 .. arr.Count - 1 } |> Seq.tryFind (fun j -> mentions arr.[j]) with
                | Some j when seq { i + 1 .. j } |> Seq.forall (fun k -> safe arr.[k] fv) ->
                    match subst a chain arr.[j] with
                    | Some s -> arr.[j] <- s; arr.RemoveAt i
                    | None -> i <- i + 1
                | _ -> i <- i + 1
            | _ -> i <- i + 1
        List.ofSeq arr
    and fuseE (e: E) = mapE fuseE fuseSS e
    fuseSS prog

let desugar (prog: Stmt list) : S list =
    arity.Clear(); namesParts.Clear()
    prevOf.Clear()
    loop <- None
    columnDecls.Clear()
    let core = stmts Map.empty prog
    if debug then debugSS core else core |> inlineRanges |> fuseChains
