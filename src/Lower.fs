/// Type-directed rewrites into plain core. The typer calls these once it knows an operand's type,
/// then types the produced (untyped) core like any other code. Typed sub-expressions pass through unchanged.
module Lower

open Ast
open Core

let private v n = mk (Var n)
let private i64 n = mk (Int n)
let private call f args = mk (Call(f, args))
let private bin op a b = mk (Bin(op, a, b))
let private seq ss e = mk (Seq(ss, e))

let private splitBody (body: S list) =
    match List.rev body with
    | Do e :: rest -> List.rev rest, e
    | _ -> body, i64 0L

/// `xs/|` or `xs/&`: the op (a fold of bools that can stop at the first T / F).
let boolFold (it: Iter) =
    match it.kind, it.body |> List.filter (function Line _ -> false | _ -> true) with
    | IFold, [ Do { k = Bin(("|" | "&") as op, { k = Var a }, { k = Var el }) } ] when a = it.acc && el = it.el -> Some op
    | _ -> None

/// A chain of map/filter stages ending in map/filter/fold/scan/each (innermost first, the head's `src` is
/// the source) becomes ONE index loop: no intermediate arrays. A single stage is the plain case.
/// `count` (`#xs[p]`): a final filter only counts what it keeps.
/// `sink` (a `lazy` call feeds the chain): no loop; the stages run in a block that `sink` passes to the call, one
/// element (`_1`) per call, and the block's value says whether more are wanted.
/// A terminal body starting with `%while(c)` stops the loop once c is false.
/// `toSet` (`xs{f}.set`): a map/filter terminal adds to a set instead of building an array first.
let rec iterInto (toSet: bool) (stages: Iter list) (srcTy: Ty) (limit: E option) (count: bool) (sink: (E -> E) option) : E =
    let s, t, n, c, r, key = Desugar.fresh "s", Desugar.fresh "t", Desugar.fresh "n", Desugar.fresh "c", Desugar.fresh "r", Desugar.fresh "k"
    let first = Desugar.fresh "first"
    let it0, term = List.head stages, List.last stages
    let guard, term =
        match term.body with
        | Do { k = Call("%while", [ g ]) } :: rest -> Some g, { term with body = rest }
        | _ -> None, term
    let stages = List.take (stages.Length - 1) stages @ [ term ]
    let it0 = if stages.Length = 1 then term else it0
    let fused = stages.Length > 1
    let isMap = (match srcTy with TMap _ -> true | _ -> false) && not fused
    let folding = term.kind = IFold || term.kind = IScan
    // a queue source drains: pop until empty, so the body may push more work onto it (a worklist loop)
    let drain = match srcTy with TQ _ | TPQ _ -> true | _ -> false
    // result kind: a single stage keeps the source's kind; a fused chain yields an array
    // (or a string when only filters run over a string)
    let resTy =
        if toSet then TSet TUnk
        elif drain then TArr TUnk
        elif not fused then srcTy
        elif srcTy = TStr && stages |> List.forall (fun st -> match st.kind with IFilter | IBucket _ -> true | _ -> false) then TStr
        else TArr TUnk
    let snapshot =
        match srcTy with
        | TArr _ -> v s
        | TMap _ when folding -> call "vals" [ v s ]
        | _ -> call "arr" [ v s ]
    // a range source is iterated as a counter (lo, lo+step, ...) instead of a materialised array
    let range = match it0.src.k with Call("range", [ a; b ]) -> Some(a, b) | _ -> None
    let pre =
        match range with
        | _ when sink.IsSome -> []
        | Some(a, b) ->
            let hi = Desugar.fresh "hi"
            [ Assign(s, a); Assign(hi, b)
              Assign(t, mk (If(bin "<=" (v s) (v hi), i64 1L, i64 -1L)))
              Assign(n, bin "*" (bin "-" (v hi) (v s)) (v t)) ]
        | None when drain -> [ Assign(s, it0.src) ]
        // a string is iterated by byte index (each element the shared 1-char string, as `chars` gives): no array
        | None when srcTy = TStr -> [ Assign(s, it0.src); Assign(n, call "len" [ v s ]) ]
        | None -> [ Assign(s, it0.src); Assign(t, snapshot); Assign(n, call "len" [ v t ]) ]
    let load =
        match range with
        | _ when sink.IsSome -> [ Assign(it0.el, v "_1"); Assign(it0.ix, v c) ]
        | _ when drain ->
            // PQ of tuples: `@` = the priority (first value), `_` = the rest; otherwise `@` counts (Q) or is the element (PQ)
            match srcTy with
            | TPQ el ->
                match resolve el with
                | TTup(_ :: rest) ->
                    let get i = mk (Index(v t, i64 (int64 i)))
                    let value = match rest with [ _ ] -> get 1 | _ -> call "tuple" (rest |> List.mapi (fun i _ -> get (i + 1)))
                    [ Assign(t, call "pop" [ v s ]); Assign(it0.ix, get 0); Assign(it0.el, value) ]
                | _ -> [ Assign(it0.el, call "pop" [ v s ]); Assign(it0.ix, v it0.el) ]
            | _ -> [ Assign(it0.el, call "pop" [ v s ]); Assign(it0.ix, v c) ]
        | _ when isMap && not folding ->
            [ Assign(key, mk (Index(v t, v c))); Assign(it0.ix, v key); Assign(it0.el, mk (Index(v s, v key))) ]
        | Some _ -> [ Assign(it0.el, bin "+" (v s) (bin "*" (v c) (v t))); Assign(it0.ix, v c) ]
        | None when srcTy = TStr -> [ Assign(it0.el, call "%charat" [ v s; v c ]); Assign(it0.ix, v c) ]
        | None -> [ Assign(it0.el, mk (Index(v t, v c))); Assign(it0.ix, v c) ]
    // mapping a map, a top-level `_ = e` assigns the value and writes it back: `m{_ = _ + 1}` updates m in place
    let writeBack (st: Iter) =
        if not (isMap && (term.kind = IMap || term.kind = IEach)) then st.body
        else
            let last = st.body.Length - 1
            st.body |> List.indexed |> List.collect (fun (i, stmt) ->
                match stmt with
                | Do { k = Bin("=", { k = Var x }, e) } when x = st.el ->
                    [ Assign(x, e); SetIdx(v s, v key, v x) ] @ (if i = last then [ Do(v x) ] else [])
                | stmt -> [ stmt ])
    let bodyE (st: Iter) =
        let ss, value = splitBody (writeBack st)
        if st.post.IsEmpty then seq ss value
        else let x = Desugar.fresh "v" in seq (ss @ [ Assign(x, value) ] @ st.post) (v x)
    let skip = i64 0L
    let when' cond (then': S list) = Do(mk (If(cond, seq then' skip, skip)))
    let empty () =
        match resTy with
        | TMap _ -> call "mapof" [ mk (Arr []); mk (Arr []) ]
        | TSet _ -> call "set" [ mk (Arr []) ]
        | TQ _ -> call "Q" [ mk (Arr []) ]
        | TPQ _ -> call "PQ" [ mk (Arr []) ]
        | _ -> mk (Arr [])
    let addTo r (x: E) =
        match resTy with
        | TMap _ -> SetIdx(v r, v key, x)
        | TSet _ | TQ _ | TPQ _ -> Do(bin "+" (v r) x)
        | _ -> Do(call "push" [ v r; x ])
    let add = addTo r
    let buckets = match term.kind with IBucket n -> List.init n (fun _ -> Desugar.fresh "b") | _ -> []
    let terminal =
        match term.kind with
        | IMap when count -> [ Do(bodyE term); Assign(r, bin "+" (v r) (i64 1L)) ]
        // `%add` puts the value in unless it is void (`xs{println:_}`): then the whole map is void (see Typer)
        | IMap -> [ Do(call "%add" [ bodyE term; (match add (v "%x") with Do e -> e | s -> seq [ s ] skip) ]) ]
        | IFilter when count -> [ when' (bodyE term) [ Assign(r, bin "+" (v r) (i64 1L)) ] ]
        | IFilter -> [ when' (bodyE term) [ add (v term.el) ] ]
        | IBucket _ ->
            let which = Desugar.fresh "which"
            let pick = List.foldBack (fun (j, b) rest -> mk (If(bin "=" (v which) (i64 (int64 j + 1L)), seq [ addTo b (v term.el) ] skip, rest))) (List.indexed buckets) skip
            [ Assign(which, bodyE term); Do pick ]
        | IFold | IScan ->
            let push = if term.kind = IScan then [ Do(call "push" [ v r; call "%own" [ v term.acc ] ]) ] else []
            // both branches give the accumulator, so a still-unknown `$` (a recursive call's result) keeps the
            // enclosing ternary's type hint instead of taking the then-branch's int
            [ Do(mk (If(v first, seq ([ Assign(term.acc, call "%own" [ v term.el ]); Assign(first, mk (Bool false)) ] @ term.post) (v term.acc),
                        seq [ Assign(term.acc, bodyE term) ] (v term.acc)))) ] @ push
        | IEach ->
            // the body's value is dropped: a map that yields it builds no result array either
            match List.rev term.body with
            | Do({ k = Iter it } as e) :: rest when it.kind = IMap ->
                [ Do(bodyE { term with body = List.rev (Do { e with k = Iter { it with kind = IEach } } :: rest) }) ]
            | _ -> [ Do(bodyE term) ]
    // stage i has its el/ix assigned; pass the element on to stage i+1 (with its own position counter)
    let counters = stages |> List.map (fun _ -> Desugar.fresh "k")
    let rec pipe i : S list =
        if i = stages.Length - 1 then terminal
        else
            let st, nxt, k = stages.[i], stages.[i + 1], counters.[i + 1]
            let pass (x: E) = [ Assign(nxt.el, x); Assign(nxt.ix, v k); Assign(k, bin "+" (v k) (i64 1L)) ] @ pipe (i + 1)
            match st.kind with
            | IMap -> pass (bodyE st)
            | _ -> [ when' (bodyE st) (pass (v st.el)) ]
    let init =
        (counters |> List.tail |> List.map (fun k -> Assign(k, skip)))
        @ (if folding then [ Assign(first, mk (Bool true)) ] else [])
        // fed by a sink block, `$` must outlive it: declare it here (its type comes from the block)
        @ (if folding && sink.IsSome then [ Assign(term.acc, call "zero" []) ] else [])
        @ (buckets |> List.map (fun b -> Assign(b, empty ())))
        @ (if count then [ Assign(r, skip) ] elif term.kind <> IFold && term.kind <> IEach && buckets.IsEmpty then [ Assign(r, empty ()) ] else [])
    // `.take:k` on a map/filter chain: stop once k results are in (a negative k keeps the last -k, so it runs to the end)
    let lim = Desugar.fresh "lim"
    let pre = match limit with Some l -> Assign(lim, l) :: pre | None -> pre
    let wants =
        match limit with
        | Some _ -> Some(bin "|" (bin "<" (v lim) skip) (bin "<" (call "len" [ v r ]) (v lim)))
        // `/|` `/&` of bools stop at the first T / F (the typer decides, it knows $'s type)
        | None -> boolFold term |> Option.map (fun op -> call "%foldmore" [ mk (Str op); v term.acc ])
    let more =
        let more = if drain then bin ">" (call "len" [ v s ]) skip else bin "<" (v c) (v n)
        let more = match guard with Some g -> bin "&" g more | None -> more
        match limit with
        | Some _ -> bin "&" more wants.Value
        | None -> more
    let step = load @ pipe 0 @ [ Assign(c, bin "+" (v c) (i64 1L)) ]
    let loop =
        match sink with
        | Some feed -> [ Assign(c, skip); Do(feed (mk (Fn(Desugar.freshId (), step @ [ Do(defaultArg wants (mk (Bool true))) ])))) ]
        | None -> [ Assign(c, skip); While(more, step) ]
    // `xs/+ * & | ^` (or `xs/{$+_}`) of nothing is the op's identity (the typer picks it from $'s type)
    let emptyFold =
        match term.kind, term.body |> List.filter (function Line _ -> false | _ -> true) with
        | IFold, [ Do { k = Bin(op, { k = Var a }, { k = Var el }) } ]
            when a = term.acc && el = term.el && List.contains op [ "+"; "*"; "&"; "|"; "^" ] ->
            [ when' (v first) [ Assign(term.acc, call "foldid" [ mk (Str op); v term.acc ]) ] ]
        | _ -> [ when' (v first) [ Do(call "panic" [ mk (Str "fold of empty collection") ]) ] ]
    let limited e = match limit with Some _ -> call "take" [ e; v lim ] | None -> e
    let result r = if resTy = TStr then call "join" [ v r; mk (Str "") ] else v r
    match term.kind with
    | IMap | IFilter when count -> seq (pre @ init @ loop) (v r)
    | IMap -> seq (pre @ init @ loop) (limited (v r))
    | IFilter -> seq (pre @ init @ loop) (limited (result r))
    | IBucket _ -> seq (pre @ init @ loop) (mk (Arr(List.map result buckets)))
    | IFold -> seq (pre @ init @ loop @ emptyFold) (v term.acc)
    | IScan -> seq (pre @ init @ loop @ emptyFold) (v r)
    | IEach -> seq (pre @ init @ loop) skip

and iter stages srcTy limit count sink = iterInto false stages srcTy limit count sink

/// `a op b` with an array on the left: elementwise, right side either scalar or array.
let broadcast op (a: E) (b: E) (bIsArr: bool) =
    let y = Desugar.fresh "y"
    let el, ix, acc = Desugar.fresh "_", Desugar.fresh "@", Desugar.fresh "$"
    let rhs = if bIsArr then mk (Index(v y, v ix)) else v y
    let map = mk (Iter { kind = IMap; src = a; el = el; ix = ix; acc = acc; body = [ Do(bin op (v el) rhs) ]; post = [] })
    if not bIsArr then seq [ Assign(y, b) ] map
    else // a longer `a` fails indexing `y`; a shorter one is caught after the loop (checked after, so `a` still fuses)
        let r = Desugar.fresh "r"
        let mismatch = mk (If(bin "!=" (call "len" [ v r ]) (call "len" [ v y ]), seq [ Do(call "panic" [ mk (Str "array length mismatch") ]) ] (i64 0L), i64 0L))
        seq [ Assign(y, b); Assign(r, map); Do mismatch ] (v r)

/// Array element conversion `[a] -> [b]` for a scalar target type.
let convArr (a: E) (castName: string) =
    let el, ix, acc = Desugar.fresh "_", Desugar.fresh "@", Desugar.fresh "$"
    mk (Iter { kind = IMap; src = a; el = el; ix = ix; acc = acc; body = [ Do(call castName [ v el ]) ]; post = [] })
