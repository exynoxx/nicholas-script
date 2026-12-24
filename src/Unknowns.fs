/// Queries with an unknown: in `x@i > x@(i+1)` an undefined letter i ranges over what it indexes, and the test gives
/// the array of indexes (keys of a map) where it holds. A test becomes the filter one would write by hand,
/// `0..#x[test]` or `m.keys[test]`, so everything after it (fusion, early stops) is the filter's.
/// The typer calls this: only it knows which names are undefined at a point, and whether x is a map.
module Unknowns

open System.Collections.Generic
open Ast
open Core

let private isComparison op = List.contains op [ "="; "!="; "<"; ">"; "<="; ">=" ]

/// A comparison, `in`, `!`, or `& | ^` with a test on some side (`on@i & x@i > 3`).
let rec private isTest (e: E) =
    match e.k with
    | Bin(("&" | "|" | "^"), a, b) -> isTest a || isTest b
    | Bin(op, _, _) -> isComparison op
    | Call("has", _) | Call("not", _) -> true
    | _ -> false

let private nameOf (e: E) = match e.k with Var n -> n | _ -> ""

/// The one-letter names `es` read (first use of each) that have no variable, nor get one inside `scope`, the
/// expression they are part of.
let private letters (undefined: string -> bool) (scope: E) (es: E list) : E list =
    let read, assigned = ResizeArray<E>(), HashSet<string>()
    let rec go (e: E) =
        match e.k with
        | Var _ -> read.Add e; e
        | Call("i|", _) -> e // `i` in an iteration block is that block's index
        | _ -> Desugar.mapE go gos e
    and gos ss =
        for s in ss do (match s with Assign(n, _) -> assigned.Add n |> ignore | _ -> ())
        List.map (Desugar.mapS go gos) ss
    go scope |> ignore
    read.Clear()
    List.iter (go >> ignore) es
    read |> Seq.distinctBy nameOf |> List.ofSeq
    |> List.filter (fun v -> let n = nameOf v in n.Length = 1 && System.Char.IsLetter n.[0] && not (assigned.Contains n) && undefined n)

/// The `c@i` pairs a test reads, inner ones first. A test inside a value and a block are queries of their own.
let private indexings (test: E) : (E * E) list =
    let found = ResizeArray<E * E>()
    let rec value (e: E) =
        if not (isTest e) then
            Desugar.mapE value id e |> ignore
            match e.k with Index(c, i) -> found.Add(c, i) | _ -> ()
        e
    let rec tests (e: E) =
        match e.k with
        | Bin(("&" | "|" | "^"), a, b) -> (tests a; tests b)
        | Call("not", [ x ]) -> tests x
        | _ when isTest e -> Desugar.mapE value id e |> ignore
        | _ -> value e |> ignore
    tests test
    List.ofSeq found

let private failOn (e: E) msg =
    let line, col = defaultArg (posOf e) (0, 0)
    failAt line col msg

let notRanged (shown: string) = $"an unknown index ranges over an array, a string or a map, not {shown}"

/// The filter a test with an unknown stands for, and statements to run before it; None for any other expression.
let query (undefined: string -> bool) (typeE: E -> E) (test: E) : (S list * E) option =
    let all = if isTest test then indexings test else []
    let unknownsIn (e: E) = letters undefined test [ e ] |> List.map nameOf
    match all |> List.collect (snd >> unknownsIn) |> List.distinct with
    | [] -> None
    | a :: b :: _ -> failOn test $"two unknowns, '{a}' and '{b}', in one query: only one undefined letter can range over an index"
    | [ n ] ->
        let mentions e = List.contains n (unknownsIn e)
        let uses = all |> List.filter (snd >> mentions)
        // n ranges over a collection it indexes as is (`x@i`), else over the first one it helps index (`x@(i+1)`)
        let isDirect (_, i: E) = (i.k = Var n)
        match uses |> List.filter (fst >> mentions >> not) with
        | [] -> None // `x{_+i}@i`: nothing to range over
        | free ->
            let u = Desugar.fresh n
            // a collection that isn't a variable is computed once, before the loop
            let temps = free |> List.choose (fun (c, _) -> match c.k with Var _ -> None | _ -> Some(c, Desugar.fresh "c", typeE c))
            let rec subst (e: E) =
                match e.k, temps |> List.tryFind (fun (c, _, _) -> obj.ReferenceEquals(c, e)) with
                | _, Some(_, t, _) -> Desugar.rebuild e (Var t)
                | Var v, _ when v = n -> Desugar.rebuild e (Var u)
                | _ -> Desugar.mapE subst (List.map substS) e
            and substS s = Desugar.mapS subst (List.map substS) s
            let domain = free |> List.tryFind isDirect |> Option.defaultValue free.Head |> fst
            let source =
                let c = subst domain
                let typed = temps |> List.tryPick (fun (d, _, t) -> if obj.ReferenceEquals(d, domain) then Some t else None)
                match resolve (typed |> Option.defaultWith (fun () -> typeE domain)).t with
                | TMap _ -> mk (Call("keys", [ c ]))
                | TArr _ | TStr -> mk (Call("range", [ mk (Int 0L); mk (Call("len", [ c ])) ]))
                | t -> failOn domain (notRanged (showTy t))
            // every other index must exist, or n is skipped
            let exists =
                uses |> List.filter (fun (c, i) -> not (isDirect (c, i) && c.k = domain.k))
                |> List.map (fun (c, i) -> mk (Call("%hasindex", [ subst c; subst i ])))
            let body = List.foldBack (fun a b -> mk (Bin("&", a, b))) exists (subst test)
            let it = { kind = IFilter; src = source; el = u; ix = Desugar.fresh "@"; acc = Desugar.fresh "$"; body = [ Do body ]; post = [] }
            Some(temps |> List.map (fun (_, t, c) -> Assign(t, c)), Desugar.rebuild test (Iter it))

/// Fails if e (not part of a query) uses an undefined letter in a way an unknown can't be used.
let rejectMisuse (undefined: string -> bool) (e: E) : unit =
    let reject (es: E list) why =
        for v in letters undefined e es do failOn v $"undefined variable '{nameOf v}': {why (nameOf v)}"
    let bare = List.filter (fun (x: E) -> x.k.IsVar)
    match e.k with
    | Index(_, i) -> reject [ i ] (fun n -> $"as an unknown it needs a test, as in x@{n} > 3, and exists only inside that test")
    | Call("slice", [ _; a; b ]) -> reject [ a; b ] (fun n -> $"an unknown is an index, as in x@{n} = 3; it can't range over slices")
    | Bin(op, a, b) when isComparison op -> reject (bare [ a; b ]) (fun n -> $"as an unknown it must index something in the test, as in x@{n} > 3")
    | Call("has", [ _; x ]) -> reject (bare [ x ]) (fun n -> $"as an unknown it must index something in the test, as in x@{n} in y")
    | _ -> ()

/// The same for an assignment into x@i.
let rejectAssign (undefined: string -> bool) (x: E) (i: E) : unit =
    for v in letters undefined i ((indexings x |> List.map snd) @ [ i ]) do
        let n = nameOf v
        failOn v $"undefined variable '{n}': this assigns, and an unknown can only be asked about; (x@{n} = v) in parentheses gives where they are equal"
