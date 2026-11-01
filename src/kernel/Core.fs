/// The small core language shared by desugar, typer and codegen, plus its printer.
module Core

open System.Text

type Ty =
    | TInt
    | TFloat
    | TStr
    | TBool
    | TArr of Ty
    | TMap of Ty * Ty
    | TCon of string * Ty list // a feature's type constructor: name, arguments (see `conShow`)
    | TTup of Ty list
    | TFn of int
    | THole of Ty option ref
    | TUnk

let rec resolve t =
    match t with
    | THole r ->
        match r.Value with
        | Some t -> resolve t
        | None -> t
    | _ -> t

/// A core node's source (line, column), kept by `{ e with .. }`; line 0 = unknown. Equal to every other position,
/// so it never changes how passes compare nodes.
[<Sealed>]
type Pos(line: int, col: int) =
    member _.Value = if line = 0 then None else Some(line, col)
    override _.Equals _ = true
    override _.GetHashCode() = 0
    interface System.IComparable with
        member _.CompareTo _ = 0

let noPos = Pos(0, 0)

type E = { k: K; t: Ty; pos: Pos }

and K =
    | Int of int64
    | Float of float
    | Str of string
    | Bool of bool
    | Var of string
    | Arr of E list
    | Bin of string * E * E
    | If of E * E * E
    | Call of string * E list // builtins/primitives
    | UserCall of string * E list       // a function instance, by name
    | StdCall of Stdlib.Sig * E list    // a runtime stdlib function: descriptors first, then the arguments
    | BlockRef of string      // a function instance passed to the stdlib as a callback
    | Desc                    // the runtime descriptor of this node's type
    | Index of E * E
    | Iter of Iter            // removed by the typer (via Lower)
    | Fn of int * S list      // block literal: id, body (params are _1.._n)
    | Conv of E               // convert to this node's t
    | Seq of S list * E

and Iter = { kind: Ast.IterKind; src: E; el: string; ix: string; acc: string; body: S list; post: S list } // post: after every iteration (`x'` state)

and S =
    | Assign of string * E
    | SetIdx of E * E * E
    | While of E * S list
    | Do of E
    | Line of int

let mk k = { k = k; t = TUnk; pos = noPos }
let typed k t = { k = k; t = t; pos = noPos }
/// e's source position, if known.
let at (e: E) = e.pos.Value
/// e placed at p (unchanged when p is unknown).
let atPos (p: (int * int) option) (e: E) = match p with Some(l, c) -> { e with pos = Pos(l, c) } | None -> e

// ---------- traversal (shared by desugar passes, features and the optimiser) ----------

/// e with f on each direct subexpression and fs on each nested statement list (a loop's body and post, a block's
/// body, a group's statements).
let mapE (f: E -> E) (fs: S list -> S list) (e: E) : E =
    let k =
        match e.k with
        | Arr xs -> Arr(List.map f xs)
        | Bin(op, a, b) -> Bin(op, f a, f b)
        | If(c, a, b) -> If(f c, f a, f b)
        | Call(g, xs) -> Call(g, List.map f xs)
        | UserCall(g, xs) -> UserCall(g, List.map f xs)
        | StdCall(sg, xs) -> StdCall(sg, List.map f xs)
        | Index(x, i) -> Index(f x, f i)
        | Iter it -> Iter { it with src = f it.src; body = fs it.body; post = fs it.post }
        | Fn(id, body) -> Fn(id, fs body)
        | Conv x -> Conv(f x)
        | Seq(ss, x) -> Seq(fs ss, f x)
        | k -> k
    { e with k = k }

/// The same for one statement's expressions; a loop body goes through `fs`.
let mapS (f: E -> E) (fs: S list -> S list) (s: S) : S =
    match s with
    | Line _ -> s
    | Do e -> Do(f e)
    | Assign(u, e) -> Assign(u, f e)
    | SetIdx(x, i, v) -> SetIdx(f x, f i, f v)
    | While(c, b) -> While(f c, fs b)

/// Calls `fe` on every expression and `fs` on every statement nested in `e` (parents first).
let rec iterE (fe: E -> unit) (fs: S -> unit) (e: E) =
    fe e
    mapE (fun x -> iterE fe fs x; x) (fun ss -> List.iter (iterS fe fs) ss; ss) e |> ignore

and iterS fe fs (s: S) =
    fs s
    mapS (fun x -> iterE fe fs x; x) (fun ss -> List.iter (iterS fe fs) ss; ss) s |> ignore

/// Facts the loop engine (`Lower`) states about the loops it emits, for the optimiser, by the variables' names before
/// typing: `c < n` loops that always terminate (counter, bound), and loads `x@i` that are in bounds (x, i).
let countedLoops = System.Collections.Generic.HashSet<string * string>()
let inBounds = System.Collections.Generic.HashSet<string * string>()
/// The name a variable had before the typer made it unique (`c%3.17` -> `c%3`).
let sourceName (u: string) = match u.LastIndexOf '.' with -1 -> u | i -> u.Substring(0, i)

/// Calls whose arguments after the first run per element or in their own scope (a match's arms): passes that
/// move code into a call's arguments only touch the first one.
let perElement = System.Collections.Generic.HashSet<string>()

/// How each TCon prints, by name (filled by the features that own the types): show of the arguments' types -> text.
let conShow = System.Collections.Generic.Dictionary<string, (Ty -> string) -> Ty list -> string>()

let rec showTy t =
    match resolve t with
    | TInt -> "int"
    | TFloat -> "float"
    | TStr -> "str"
    | TBool -> "bool"
    | TArr e -> "[" + showTy e + "]"
    | TMap(k, v) -> "{" + showTy k + ":" + showTy v + "}"
    | TCon(n, ts) ->
        match conShow.TryGetValue n with
        | true, f -> f showTy ts
        | _ -> n + " " + (ts |> List.map showTy |> String.concat " ")
    | TTup ts -> "(" + (ts |> List.map showTy |> String.concat ",") + ")"
    | TFn id -> $"fn{id}"
    | THole _ -> "?"
    | TUnk -> ""

/// Prints core as NS-like text; typed nodes get a `:type` suffix on variables, calls and conversions.
let rec showE (e: E) : string =
    let ann s = if e.t = TUnk then s else s + ":" + showTy e.t
    match e.k with
    | Int v -> string v
    | Float v -> $"{v}"
    | Str s -> Ast.quote s
    | Bool b -> if b then "T" else "F"
    | Var n -> ann n
    | Arr xs -> "[" + (xs |> List.map showE |> String.concat ",") + "]"
    | Bin(op, a, b) -> "(" + showE a + op + showE b + ")"
    | If(c, a, b) -> "(" + showE c + " ? " + showE a + " : " + showE b + ")"
    | Call(f, args) -> ann (f + "(" + (args |> List.map showE |> String.concat ", ") + ")")
    | UserCall(f, args) -> showE { e with k = Call("@" + f, args) }
    | StdCall(sg, args) -> showE { e with k = Call(sg.csym, args) }
    | BlockRef f -> "&" + f
    | Desc -> ann "desc"
    | Index(x, i) -> showE x + "@" + showE i
    | Iter it -> $"{Ast.showKind it.kind}({showE it.src}){{{it.el} {it.ix} {it.acc}| {showBody (it.body @ it.post)}}}"
    | Fn(id, body) -> $"fn{id}{{{showBody body}}}"
    | Conv x -> ann ("conv(" + showE x + ")")
    | Seq(ss, x) -> "(" + showBody ss + "; " + showE x + ")"

and showBody ss = ss |> List.choose (function Line _ -> None | s -> Some(showS 0 s)) |> String.concat "; "

and showS ind s =
    let pad = String.replicate ind "  "
    match s with
    | Assign(n, e) -> pad + n + " = " + showE e
    | SetIdx(x, i, v) -> pad + showE x + "@" + showE i + " = " + showE v
    | Do e -> pad + showE e
    | Line n -> pad + $"# line {n}"
    | While(c, body) ->
        let sb = StringBuilder()
        sb.Append(pad + showE c + " ~{\n") |> ignore
        for s in body do
            match s with
            | Line _ -> ()
            | s -> sb.Append(showS (ind + 1) s + "\n") |> ignore
        sb.Append(pad + "}").ToString()

let showStmts (ss: S list) =
    ss |> List.choose (function Line _ -> None | s -> Some(showS 0 s)) |> String.concat "\n"
