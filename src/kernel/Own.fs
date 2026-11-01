/// Array ownership: arrays are values, so storing one that something else still references stores a copy. The
/// typer (and its features) call `own` where a value is stored; the optimiser calls `useVar` when it reuses a
/// variable. Reference counting itself is Codegen's (plus Opt's borrow inference and in-place reuse).
module Own

open System.Collections.Generic
open Core

/// Is a primitive call's result a fresh array nothing else references? By name; the default is yes.
let freshness = Dictionary<string, E -> bool>()

/// Generated temporaries (`%` in the name) whose every assignment so far stored a fresh array; a group
/// (a lowered loop) yielding one hands it over. Recorded by the typer.
let freshTemps = Dictionary<string, bool>()

/// Does `e` build a new array that nothing else references? Variables, elements of containers (and
/// branches or groups yielding one) are shared; a slice or stdlib result of nested arrays shares the inner
/// arrays of its arguments, unless those are fresh themselves.
let rec fresh (e: E) =
    let nested = match resolve e.t with TArr el -> (match resolve el with TArr _ -> true | _ -> false) | _ -> false
    let freshArg (a: E) =
        match a.k, resolve a.t with
        | Desc, _ | BlockRef _, _ -> true
        | _, TArr _ -> fresh a
        | _, (TInt | TFloat | TStr | TBool) -> true
        | _ -> false
    match e.k with
    | Seq(_, { k = Var u }) -> (match freshTemps.TryGetValue u with | true, f -> f | _ -> false) // a group's own result
    | Var _ | Index _ -> false
    | Call(f, _) when freshness.ContainsKey f -> freshness.[f] e
    | StdCall(sg, args) -> (match sg.ret with Stdlib.SVar _ -> false | _ -> true) && (not nested || List.forall freshArg args)
    | If(_, a, b) -> fresh a && fresh b
    | Seq(_, x) -> fresh x
    | _ -> true

/// Copies e when it is an array that is not fresh (only the branches that need it); `local` variables die
/// here, so they are handed over.
let rec ownIn (local: string -> bool) (e: E) =
    match resolve e.t, e.k with
    | TArr _, _ when fresh e -> e
    | TArr _, Var u when local u -> e
    | TArr _, If(c, a, b) -> typed (If(c, ownIn local a, ownIn local b)) e.t
    | TArr _, Seq(ss, x) -> typed (Seq(ss, ownIn local x)) e.t
    | TArr _, _ -> typed (Call("copy", [ e ])) e.t
    | _ -> e

let own = ownIn (fun _ -> false)

/// A read of `u`; arrays are values, so every use gets its own copy, as `own` does for `x = u`.
let useVar (u: string) (t: Ty) =
    let v = typed (Var u) t
    match resolve t with
    | TArr _ -> typed (Call("copy", [ v ])) t
    | _ -> v
