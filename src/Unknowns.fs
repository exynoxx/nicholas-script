/// Queries with an unknown: in `x@i > x@(i+1)` an undefined letter i ranges over what it indexes, and the test gives
/// the array of indexes (keys of a map) where it holds. A test becomes the filter one would write by hand,
/// `0..#x[test]` or `m.keys[test]`, so everything after it (fusion, early stops) is the filter's.
/// The typer calls this: only it knows which names are undefined at a point, and whether x is a map.
module Unknowns

open System.Collections.Generic
open Ast
open Core

let private failOn (e: E) msg =
    let line, col = defaultArg (posOf e) (0, 0)
    failAt line col msg

/// The names assigned anywhere in e.
let private assigned (e: E) : HashSet<string> =
    let names = HashSet<string>()
    let rec go e = Desugar.mapE go (List.map goS) e
    and goS s =
        (match s with Assign(n, _) -> names.Add n |> ignore | _ -> ())
        Desugar.mapS go (List.map goS) s
    go e |> ignore
    names

/// Can a name be an unknown in `scope`: a letter without a variable, there or by an assignment in scope itself?
let private unknownIn (undefined: string -> bool) (scope: E) =
    let own = assigned scope
    fun n -> Desugar.isLetter n && not (own.Contains n) && undefined n

/// `coll@index` in a test. When the test assigns the variable it indexes (`(t = c; t@i)`, also what `c@%i` parses to),
/// coll is the value assigned.
type private Read = { node: E; coll: E; index: E }

/// The indexes a test reads, inner ones first; not those in blocks or in tests inside its values.
let private readsOf (test: E) : Read list =
    let found, values = ResizeArray<Read>(), Dictionary<string, E>()
    let rec value (e: E) =
        match e.k with
        | Fn _ -> ()
        | _ when isTest e -> ()
        | Iter { src = src } | MatchOn(src, _, _, _) -> value src
        | Seq(ss, x) ->
            for s in ss do
                match s with
                | Assign(n, v) -> (value v; values.[n] <- v)
                | Do v -> value v
                | _ -> ()
            value x
        | _ ->
            operands e
            match e.k with
            | Index({ k = Var v }, i) when values.ContainsKey v -> found.Add { node = e; coll = values.[v]; index = i }
            | Index(c, i) -> found.Add { node = e; coll = c; index = i }
            | _ -> ()
    and operands e = Desugar.mapE (fun x -> value x; x) id e |> ignore
    let rec tests (e: E) =
        match e.k with
        | Bin(("&" | "|" | "^"), a, b) -> (tests a; tests b)
        | Call("not", [ x ]) -> tests x
        | _ when isTest e -> operands e
        | _ -> value e
    tests test
    List.ofSeq found

let private nameOf (e: E) = match e.k with Var n -> n | _ -> ""

/// The unknowns (as `Var` nodes) that e, a value, leaves open: not those of the queries in it, nor what its blocks read.
let rec private openIn (unknown: string -> bool) (e: E) : E list =
    match e.k with
    | Var n -> if unknown n then [ e ] else []
    | Fn _ | Call("i|", _) -> []
    | Iter { src = src } | MatchOn(src, _, _, _) -> openIn unknown src
    | _ when isTest e && not (unknownsOf unknown e).IsEmpty -> []
    | _ ->
        let found = ResizeArray<E>()
        let part x = (found.AddRange(openIn unknown x); x)
        Desugar.mapE part (List.map (Desugar.mapS part id)) e |> ignore
        List.ofSeq found

/// The names of the unknowns a test asks for.
and private unknownsOf (unknown: string -> bool) (test: E) : string list =
    readsOf test |> List.collect (fun r -> openIn unknown r.index) |> List.map nameOf |> List.distinct

/// The filter a test with an unknown stands for, and statements to run before it; None for any other expression.
let query (undefined: string -> bool) (typeE: E -> E) (test: E) : (S list * E) option =
    match (if isTest test then unknownsOf (unknownIn undefined test) test else []) with
    | [] -> None
    | a :: b :: _ -> failOn test $"two unknowns, '{a}' and '{b}', in one query: only one undefined letter can range over an index"
    | [ n ] ->
        let own = assigned test
        let mentions (e: E) = Desugar.reads e |> List.contains n
        let local (e: E) = Desugar.reads e |> List.exists own.Contains
        let isFree r = not (mentions r.coll || local r.coll)
        // `a & b`: b's indexes are computed after a, so a can guard them (`i > 0 & x@(6/i) = 2`)
        let rec conjuncts (e: E) = match e.k with Bin("&", a, b) -> conjuncts a @ conjuncts b | _ -> [ e ]
        let parts = conjuncts test |> List.map (fun c -> c, readsOf c |> List.filter (fun r -> mentions r.index || mentions r.coll))
        let uses = List.collect snd parts
        match uses |> List.filter isFree with
        | [] -> None // `x{_+i}@i`: nothing to range over
        | free ->
            // the collections, each with its type and the variable holding it: computed once, before the loop
            let colls = Dictionary<E, K * Ty>(HashIdentity.Reference)
            let before = ResizeArray<S>()
            for r in free do
                if not (colls.ContainsKey r.coll) then
                    let c = typeE r.coll
                    match c.k, r.coll.k with
                    | Var _, Var _ -> colls.[r.coll] <- (r.coll.k, c.t)
                    | _ -> // a bare `f` too, when it calls a block
                        let t = Desugar.fresh "c"
                        before.Add(Assign(t, c))
                        colls.[r.coll] <- (Var t, c.t)
            let variable (coll: E) = fst colls.[coll]
            // n ranges over a collection it indexes as is (`x@i`), else over the first one it helps index (`x@(i+1)`)
            let isDirect r = (r.index.k = Var n)
            let domain = (free |> List.tryFind isDirect |> Option.defaultValue free.Head).coll
            let source =
                match resolve (snd colls.[domain]) with
                | TMap _ -> mk (Call("keys", [ mk (variable domain) ]))
                | TArr _ | TStr -> mk (Call("range", [ mk (Int 0L); mk (Call("len", [ mk (variable domain) ])) ]))
                | t -> failOn domain $"an unknown index ranges over an array, a string or a map, not {showTy t}"
            let u = Desugar.fresh n
            // an index that is computed is computed once, for the check that it exists and the read
            let indexes = Dictionary<E, string>(HashIdentity.Reference)
            let rec subst (e: E) =
                match e.k with
                | _ when colls.ContainsKey e -> Desugar.rebuild e (variable e)
                | Index(c, _) when indexes.ContainsKey e -> Desugar.rebuild e (Index(subst c, mk (Var indexes.[e])))
                | Var v when v = n -> Desugar.rebuild e (Var u)
                | _ -> Desugar.mapE subst (List.map substS) e
            and substS s = Desugar.mapS subst (List.map substS) s
            let exists (r: Read) =
                let inDomain = isDirect r && isFree r && variable r.coll = variable domain
                if inDomain || local r.index then None else
                let i = subst r.index
                let check i = mk (Call("%hasindex", [ subst r.coll; i; mk (Bool(not (mentions r.index))) ]))
                match i.k with
                | Int _ | Var _ -> Some(check i)
                | _ ->
                    let t = Desugar.fresh "i"
                    let c = check (mk (Var t))
                    indexes.[r.node] <- t
                    Some(mk (Seq([ Assign(t, i) ], c)))
            let body =
                parts |> List.collect (fun (c, reads) -> let checks = List.choose exists reads in checks @ [ subst c ])
                |> List.reduceBack (fun a b -> mk (Bin("&", a, b)))
            let it = { kind = IFilter; src = source; el = u; ix = Desugar.fresh "@"; acc = Desugar.fresh "$"; body = [ Do body ]; post = [] }
            Some(List.ofSeq before, Desugar.rebuild test (Iter it))

/// Fails if e (not part of a query) uses an undefined letter in a way an unknown can't be used.
let rejectMisuse (undefined: string -> bool) (e: E) : unit =
    let reject (es: E list) why =
        for v in List.collect (openIn (unknownIn undefined e)) es do failOn v $"undefined variable '{nameOf v}': {why (nameOf v)}"
    let bare = List.filter (fun (x: E) -> x.k.IsVar)
    match e.k with
    | Index(_, i) -> reject [ i ] (fun n -> $"as an unknown it needs a test, as in x@{n} > 3, and exists only inside that test")
    | Call("slice", [ _; a; b ]) -> reject [ a; b ] (fun n -> $"an unknown is an index, as in x@{n} = 3; it can't range over slices")
    | Bin(_, a, b) | Call("has", [ a; b ]) when isTest e -> reject (bare [ a; b ]) (fun n -> $"as an unknown it must index something in the test, as in x@{n} > 3")
    | _ -> ()

/// The same for an assignment into x@i.
let rejectAssign (undefined: string -> bool) (x: E) (i: E) : unit =
    for v in (readsOf x |> List.map _.index) @ [ i ] |> List.collect (openIn (unknownIn undefined i)) do
        let n = nameOf v
        failOn v $"undefined variable '{n}': this assigns, and an unknown can only be asked about; (x@{n} = v) in parentheses gives where they are equal"
