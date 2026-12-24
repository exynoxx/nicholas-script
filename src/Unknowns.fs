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
    Desugar.visitE ignore (function Assign(n, _) -> names.Add n |> ignore | _ -> ()) e |> ignore
    names

/// Can a name be an unknown in `scope`: a letter without a variable, there or by an assignment in scope itself?
let private unknownIn (undefined: string -> bool) (scope: E) =
    let own = assigned scope
    fun n -> Desugar.isLetter n && not (own.Contains n) && undefined n

/// `coll@index` in a test. When the test assigns the variable it indexes (`(t = c; t@i)`, also what `c@%i` parses to),
/// coll is the value assigned and local that variable.
type private Read = { coll: E; local: string; index: E }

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
            | Index({ k = Var v }, i) when values.ContainsKey v -> found.Add { coll = values.[v]; local = v; index = i }
            | Index(c, i) -> found.Add { coll = c; local = ""; index = i }
            | _ -> ()
    and operands e = Desugar.mapE (fun x -> value x; x) id e |> ignore
    let rec tests (e: E) =
        match e.k with
        | Bin(("&" | "|" | "^"), a, b) -> (tests a; tests b)
        | Call("not", [ x ]) | Seq([], x) -> tests x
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
        let isFree r = not (mentions r.coll || Desugar.reads r.coll |> List.exists own.Contains)
        let isUse r = mentions r.index || mentions r.coll
        match readsOf test |> List.filter (fun r -> isUse r && isFree r) with
        | [] -> None // `x{_+i}@i`: nothing to range over
        | free ->
            // the parts of the test that are computed once, up front, and the variables holding them
            let held = Dictionary<E, K>(HashIdentity.Reference)
            let hold (e: E) (value: E) =
                let t = Desugar.fresh "u"
                held.[e] <- Var t
                Assign(t, value)
            // the collections, before the loop
            let types = Dictionary<E, Ty>(HashIdentity.Reference)
            let before =
                [ for r in free do
                    if not (types.ContainsKey r.coll) then
                        let c = typeE r.coll
                        types.[r.coll] <- c.t
                        match c.k, r.coll.k with
                        | Var _, Var _ -> held.[r.coll] <- r.coll.k
                        | _ -> hold r.coll c ] // a bare `f` too, when it calls a block
            // n ranges over a collection it indexes as is (`x@i`), else over the first one it helps index (`x@(i+1)`)
            let isDirect r = (r.index.k = Var n)
            let domain = (free |> List.tryFind isDirect |> Option.defaultValue free.Head).coll
            let source =
                match resolve types.[domain] with
                | TMap _ -> mk (Call("%gen", [ mk (Str "keys"); mk held.[domain] ]))
                | TArr _ | TStr -> mk (Call("range", [ mk (Int 0L); mk (Call("len", [ mk held.[domain] ])) ]))
                | t -> failOn domain $"an unknown index ranges over an array, a string or a map, not {showTy t}"
            let u = Desugar.fresh n
            let rec subst (e: E) =
                match e.k with
                | _ when held.ContainsKey e -> Desugar.rebuild e held.[e]
                | Var v when v = n -> Desugar.rebuild e (Var u)
                | _ -> Desugar.mapE subst (List.map substS) e
            and substS s = Desugar.mapS subst (List.map substS) s
            // the check that an index exists, holding the index and its collection for the read that follows
            let exists (r: Read) =
                let elsewhere v = v <> r.local && own.Contains v && not ((assigned r.index).Contains v)
                if isDirect r && isFree r && held.[r.coll] = held.[domain] then None
                elif Desugar.reads r.index |> List.exists elsewhere then None // `(j = i+1; x@j)`: known only at the read
                else
                    // `t@(#t-i)` where the test assigns t: the assignment comes later, so t is the held collection
                    // (parts already held stay the nodes `subst` knows)
                    let rec unnamed (e: E) =
                        match e.k with
                        | _ when held.ContainsKey e -> e
                        | Var v when v = r.local -> r.coll
                        | _ -> Desugar.mapE unnamed id e
                    let part (e: E) value = match e.k with Int _ | Var _ -> [] | _ when held.ContainsKey e -> [] | _ -> [ hold e (subst value) ]
                    let coll = part r.coll r.coll
                    let index = part r.index (unnamed r.index)
                    Some(mk (Seq(coll @ index, mk (Call("%hasindex", [ subst r.coll; subst r.index; mk (Bool(not (mentions r.index))) ])))))
            // the test with, in each operand of its `&`s, the checks first; a failed one makes the operand, so the test, false
            let rec guarded (e: E) =
                match e.k with
                | Bin("&", a, b) -> (let a = guarded a in Desugar.rebuild e (Bin("&", a, guarded b)))
                | _ ->
                    match readsOf e |> List.filter isUse |> List.choose exists with
                    | [] -> subst e
                    | checks -> mk (If(List.reduce (fun a b -> mk (Bin("&", a, b))) checks, subst e, mk (Call("%void", []))))
            let body = guarded test
            let it = { kind = IFilter; src = source; el = u; ix = Desugar.fresh "@"; acc = Desugar.fresh "$"; body = [ Do body ]; post = [] }
            Some(before, Desugar.rebuild test (Iter it))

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
