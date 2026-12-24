/// Stage 1: source -> tokens. All context-sensitive token decisions live here.
module Lexer

open System
open System.Text
open System.Collections.Generic
open Ast

let private symbols =
    [ ">>>="; ">>>"; "^^="; "**="; "++="; "<<="; ">>="; "^^"; "**"; "++"; "<<"; ">>"; "^="; "!="; "<="; ">="; ".."; "->"; "=>"; "+="; "-="; "*="; "/="; "%="; "&="; "|="; "??="; "??"; ":="
      "+"; "-"; "*"; "/"; "%"; "="; "<"; ">"; "&"; "|"; "^"; "?"; ":"; ","; "."; "("; ")"; "["; "]"; "{"; "}"; "#"; "!" ]

/// A block (or a filter's next test, after a comma) starting with one of these gets an implicit `_` on its left (operator section).
let private sectionOps = set [ "+"; "*"; "**"; "/"; "%"; "^^"; "++"; "^"; "<<"; ">>"; ">>>"; ">>>"; "="; "!="; "<"; ">"; "<="; ">="; "&"; "|" ]
let private openers = set [ "{"; "m{"; "f["; "/{"; "\\{"; "${"; "%{" ]
let private foldOps = [ "+"; "*"; ">"; "<"; "&"; "|"; "^"; "-" ]

/// `startCol` is the column of src's first character (interpolations are lexed on their own).
let private opener (o: char) = match o with '?' -> "?[" | 'f' -> "[" | o -> string o

let lex (src: string) (startLine: int) (startCol: int) : Token list =
    let toks = ResizeArray<Token>()
    let stack = Stack<char * int * int>() // open bracket, its line and column
    let openIndents = Stack<int>() // the indentation of each open bracket's line
    // the first bracket closed on a line indented less than its own: likely the one missing its closer
    let mutable dedentClosed = None
    let n = src.Length
    let mutable i = 0
    let mutable line = startLine
    let mutable lineStart = 1 - startCol // index of the current line's first character
    // where the token being lexed starts
    let mutable tokLine, tokCol = line, 0
    let mutable tokGap = false
    let mark () = (tokLine <- line; tokCol <- i - lineStart + 1; tokGap <- i > 0 && Char.IsWhiteSpace src.[i - 1])
    let mutable sectionPending = false
    let mutable stmtIndent = 0 // indentation of the line the current statement starts on
    let at k = if i + k < n then src.[i + k] else '\000'
    let skipWs j =
        let mutable j = j
        while j < n && (src.[j] = ' ' || src.[j] = '\t') do j <- j + 1
        j
    let skipWsNl j =
        let mutable j = j
        while j < n && " \t\r\n".IndexOf src.[j] >= 0 do j <- j + 1
        j
    let lineIndent () = let s = max lineStart 0 in skipWs s - s
    let last () = if toks.Count = 0 then TERM else toks.[toks.Count - 1].tok
    let endsExpr () =
        match last () with
        | INT _ | FLOAT _ | STR _ | BOOL _ | ID _ | FOLDOP _ | SCANOP _ -> true
        | SYM (")" | "]" | "}") -> true
        | _ -> false
    // `f = ?[ arms ]` defines a filter function (`f = { _ ?[ arms ] }`)
    let assignedFn () =
        toks.Count >= 2 && last () = SYM "=" && (match toks.[toks.Count - 2].tok with ID _ -> true | _ -> false)
    let add t =
        let gap =
            match last () with
            | TERM -> false
            | SYM s when s = "," || s.EndsWith "(" || s.EndsWith "[" || s.EndsWith "{" -> false
            | _ -> tokGap
        if sectionPending then
            sectionPending <- false
            match t with
            | SYM s when sectionOps.Contains s -> toks.Add { tok = ID "_"; line = tokLine; col = tokCol; gap = gap }
            | _ -> ()
        toks.Add { tok = t; line = tokLine; col = tokCol; gap = gap }
    // stmtIndent when each open bracket opened: a bracket's lines don't change the statement's indentation
    let indents = Stack<int>()
    let sym s =
        add (SYM s)
        let depth = stack.Count
        match s with
        | "(" -> stack.Push('(', tokLine, tokCol)
        | "f[" -> stack.Push('f', tokLine, tokCol) // a filter holds statements, like a block
        | "[" | "%[" | "Q[" | "PQ[" | "BT[" -> stack.Push('[', tokLine, tokCol)
        | "{" | "m{" | "~{" | "/{" | "\\{" | "?{" | "${" | "%{" -> stack.Push('{', tokLine, tokCol)
        | "?[" -> stack.Push('?', tokLine, tokCol)
        | ")" | "]" | "}" ->
            if stack.Count = 0 then failAt tokLine tokCol $"'{s}' has no matching opening bracket"
            let o, l, c = stack.Pop()
            if openIndents.Pop() > lineIndent () && dedentClosed.IsNone then dedentClosed <- Some(o, l, c)
            let want = match o with '(' -> ")" | '[' | '?' | 'f' -> "]" | _ -> "}"
            if s <> want then failAt tokLine tokCol $"expected '{want}' to close the '{opener o}' at {l}:{c}, found '{s}'"
            stmtIndent <- indents.Pop()
        | _ -> ()
        if stack.Count > depth then (indents.Push stmtIndent; openIndents.Push(lineIndent ()))
        // each test of a filter's comma list may be a section too: `xs[<p, >p]`
        if openers.Contains s || (s = "," && stack.Count > 0 && (let o, _, _ = stack.Peek() in o = 'f')) then sectionPending <- true
    let term () =
        match last () with
        | TERM -> ()
        | _ when toks.Count = 0 -> ()
        | _ -> add TERM
    /// `/op` is a fold, except `/-` followed by an operand (`10/-x`, `10/-#x`, `10/-.5`):
    /// `-` is the only fold operator that is also a prefix operator.
    let tryOpAfter () =
        foldOps |> List.tryFind (fun op ->
            if at 1 <> op.[0] then false
            elif op <> "-" then true
            else
                let k = skipWs (i + 2) - i
                let c = at k
                not (Char.IsLetterOrDigit c || "_$@\"(-".IndexOf c >= 0
                     || (c = '#' && " \t\r\n\000".IndexOf(at (k + 1)) < 0)
                     || (c = '.' && Char.IsAsciiDigit(at (k + 1))) || (c = '%' && at (k + 1) = '[')))
    /// From the '"' at j: the index of the closing '"' (escapes skipped), or n if there is none.
    let skipString j =
        let mutable j = j + 1
        while j < n && src.[j] <> '"' do j <- j + (if src.[j] = '\\' then 2 else 1)
        min j n
    /// At `?[`: is this `c ?[..] : d`, a ternary whose branch is an array literal? (else a `?[ ]` match filter)
    /// Not when the brackets can't hold an array literal (`?[>4]`, `?[1 => T; _]`), nor when an earlier `?` of
    /// this statement still waits for its `:` (`c ? xs?[1] : ys`: that `:` is the outer ternary's).
    let ternaryArray () =
        let mutable j, depth = i + 1, 0
        let mutable fin, arms = false, false
        while j < n && not fin do
            match src.[j] with
            | '"' -> j <- skipString j
            | '(' | '[' | '{' -> depth <- depth + 1
            | ')' | ']' | '}' -> (depth <- depth - 1; if depth = 0 then fin <- true)
            | ';' when depth = 1 -> arms <- true
            | '=' when depth = 1 && j + 1 < n && src.[j + 1] = '>' -> arms <- true
            | _ -> ()
            if not fin then j <- j + 1
        let f = skipWs (i + 2)
        let compares = "<>=".IndexOf(at (f - i)) >= 0 || (at (f - i) = '!' && at (f - i + 1) = '=')
        // `?`s at this bracket depth since the statement began that no later `:` answers (`println:` is not one)
        let mutable k, d, pending, colons = toks.Count - 1, 0, 0, 0
        while k >= 0 && toks.[k].tok <> TERM && d >= 0 do
            match toks.[k].tok with
            | SYM(")" | "]" | "}") -> d <- d + 1
            | SYM s when s.EndsWith "(" || s.EndsWith "[" || s.EndsWith "{" -> d <- d - 1
            | SYM "?" when d = 0 -> if colons > 0 then colons <- colons - 1 else pending <- pending + 1
            | SYM ":" when d = 0 -> colons <- colons + 1
            | _ -> ()
            k <- k - 1
        let k = skipWs (j + 1)
        k < n && src.[k] = ':' && not arms && not compares && pending <= 0
    /// Advances `line` past the line breaks in src[a..b) (strings can span lines).
    let countLines a b =
        for j in a .. min b n - 1 do
            if src.[j] = '\n' || (src.[j] = '\r' && (j + 1 >= n || src.[j + 1] <> '\n')) then (line <- line + 1; lineStart <- j + 1)
    let lexString () =
        i <- i + 1
        let parts = ResizeArray<Part>()
        let buf = StringBuilder()
        let flush () = if buf.Length > 0 then (parts.Add(Lit(buf.ToString())); buf.Clear() |> ignore)
        while i < n && src.[i] <> '"' do
            match src.[i] with
            | '\\' ->
                let c = at 1
                buf.Append(match c with 'n' -> '\n' | 't' -> '\t' | c -> c) |> ignore
                countLines (i + 1) (i + 2)
                i <- i + 2
            | '{' ->
                flush ()
                let start = i + 1
                let codeLine, codeCol = line, start - lineStart + 1
                let mutable depth = 1
                i <- i + 1
                while depth > 0 do
                    if i >= n then failAt tokLine tokCol "string interpolation '{' is never closed"
                    match src.[i] with
                    | '{' -> depth <- depth + 1
                    | '}' -> depth <- depth - 1
                    | '"' -> i <- skipString i
                    | _ -> ()
                    i <- i + 1
                parts.Add(Code(src.Substring(start, i - 1 - start), codeLine, codeCol))
                countLines start i
            | c ->
                countLines i (i + 1)
                buf.Append c |> ignore
                i <- i + 1
        if i >= n then failAt tokLine tokCol "string is never closed (missing '\"')"
        i <- i + 1
        flush ()
        if parts.Count = 0 then parts.Add(Lit "")
        add (STR(List.ofSeq parts))
    let lexNumber () =
        let start = i
        if src.[i] = '-' then i <- i + 1
        if at 0 = '0' && (at 1 = 'x' || at 1 = 'b') then
            // 0xff / 0b101: 64-bit patterns, values >= 2^63 wrap to negative
            let radix = if at 1 = 'x' then 16 else 2
            let neg = src.[start] = '-'
            i <- i + 2
            let ds = i
            while Uri.IsHexDigit(at 0) && (radix = 16 || at 0 = '0' || at 0 = '1') do i <- i + 1
            if i = ds then failAt tokLine tokCol $"'0{src.[ds - 1]}' needs digits after it"
            let style = if radix = 16 then Globalization.NumberStyles.AllowHexSpecifier else Globalization.NumberStyles.AllowBinarySpecifier
            match UInt64.TryParse(src.AsSpan(ds, i - ds), style, null) with
            | true, v -> add (INT(if neg then -(int64 v) else int64 v))
            | _ -> failAt tokLine tokCol $"number '{src.Substring(start, i - start)}' doesn't fit in 64 bits"
        else
        // `1e5`: there are no exponent literals; suggest the number written out
        let noExponent () =
            let e = if at 1 = '+' || at 1 = '-' then 2 else 1
            if (at 0 = 'e' || at 0 = 'E') && Char.IsAsciiDigit(at e) then
                let mutable j = i + e
                while j < n && Char.IsAsciiDigit src.[j] do j <- j + 1
                let lit = src.Substring(start, j - start)
                let v = Double.Parse(lit, Globalization.CultureInfo.InvariantCulture)
                let written =
                    if Double.IsInfinity v || abs v >= 1e18 || (v <> 0.0 && abs v < 1e-15) then "the digits out"
                    elif v = floor v then string (int64 v) + (if lit.Contains '.' then ".0" else "")
                    else v.ToString("0.###############", Globalization.CultureInfo.InvariantCulture)
                failAt tokLine tokCol $"'{lit}': NS has no exponent literals; write {written}"
        while Char.IsAsciiDigit(at 0) do i <- i + 1
        let text = src.Substring(start, i - start)
        if at 0 = '.' && Char.IsAsciiDigit(at 1) then
            i <- i + 1
            while Char.IsAsciiDigit(at 0) do i <- i + 1
            noExponent ()
            let v = Double.Parse(src.Substring(start, i - start), Globalization.CultureInfo.InvariantCulture)
            if Double.IsInfinity v then failAt tokLine tokCol $"number '{src.Substring(start, i - start)}' is too large for a float"
            add (FLOAT v)
        else
            noExponent ()
            match Int64.TryParse text with
            | true, v -> add (INT v)
            | _ -> failAt tokLine tokCol $"number '{text}' is too large for an int (max {Int64.MaxValue})"
    while i < n do
        mark ()
        let c = src.[i]
        let digitNext k = Char.IsAsciiDigit(at k) || (at k = '.' && Char.IsAsciiDigit(at (k + 1)))
        if c = ' ' || c = '\t' then i <- i + 1
        elif c = '\n' || c = '\r' then // \r\n, or a lone \r, ends a line too (as File.ReadAllLines splits)
            line <- line + 1
            i <- i + (if c = '\r' && at 1 = '\n' then 2 else 1)
            lineStart <- i
            let inParens = stack.Count > 0 && (let o, _, _ = stack.Peek() in o <> '{' && o <> '?' && o <> 'f')
            let indent = skipWs i - i
            match last () with
            | SYM s when s.EndsWith "(" || s.EndsWith "[" || s.EndsWith "{" -> stmtIndent <- indent
            // a trailing operator continues the statement only onto a more indented line, so a
            // forgotten operand errors on its own line instead of swallowing the next statement;
            // a trailing `..` is an open-ended slice (`s@1..`), not an operator
            | SYM s when s <> ")" && s <> "]" && s <> "}" && (inParens || (indent > stmtIndent && s <> "..")) -> ()
            // so does a more indented line that starts with a binary operator or a map `{`
            | _ when indent > stmtIndent && endsExpr ()
                     && ("+-*/\\%=<>&|^?:{".IndexOf(at indent) >= 0 || (at indent = '!' && at (indent + 1) = '=')) -> ()
            | _ -> if not inParens then (term (); stmtIndent <- indent)
        elif c = '#' && (" \t\r\n\000".IndexOf(at 1) >= 0) then
            while i < n && src.[i] <> '\n' && src.[i] <> '\r' do i <- i + 1
        elif c = ';' && stack.Count > 0 && (let o, _, _ = stack.Peek() in o = '[') then
            failAt line (i - lineStart + 1) "';' inside [ ]: separate elements with ','"
        elif c = ';' then (term (); i <- i + 1)
        elif Char.IsAsciiDigit c || (c = '.' && Char.IsAsciiDigit(at 1) && not (endsExpr ())) then lexNumber ()
        elif c = '-' && digitNext 1 && not (endsExpr ()) then lexNumber ()
        elif c = '"' then lexString ()
        elif c = '$' && at 1 = '{' && endsExpr () then (sym "${"; i <- i + 2) // `x${key}` sorts by key
        elif c = '$' then (add (ID "$"); i <- i + 1)
        elif c = '%' && at 1 = '{' && endsExpr () then (sym "%{"; i <- i + 2) // `x%{…}` once: map skipping seen elements
        elif c = '_' then
            let start = i
            i <- i + 1
            while Char.IsAsciiDigit(at 0) do i <- i + 1
            add (ID(src.Substring(start, i - start)))
        elif Char.IsLetter c then
            let start = i
            while Char.IsLetterOrDigit(at 0) || at 0 = '_' do i <- i + 1
            let w = src.Substring(start, i - start)
            match w with
            | "T" -> add (BOOL true)
            | "F" -> add (BOOL false)
            | ("Q" | "PQ" | "BT") when at 0 = '[' && not (endsExpr ()) -> (i <- i + 1; sym (w + "["))
            | _ -> add (ID w)
        elif c = '@' then
            if endsExpr () then
                if at 1 = '?' || at 1 = '%' then (sym ("@" + string (at 1)); i <- i + 2) else (sym "@"; i <- i + 1)
            else (add (ID "@"); i <- i + 1)
        elif (c = '/' || c = '\\') && endsExpr () && (let j = skipWsNl (i + 1) in j < n && src.[j] = '{') then
            // `x / {..}` is a fold too: dividing by a block can never type-check. The `{` may be on the next line.
            sym (string c + "{")
            let j = skipWsNl (i + 1)
            for k in i + 1 .. j - 1 do
                if src.[k] = '\n' then (line <- line + 1; lineStart <- k + 1)
            i <- j + 1
        elif (c = '/' || c = '\\') && endsExpr () && (tryOpAfter ()).IsSome then
            let op = (tryOpAfter ()).Value
            add (if c = '/' then FOLDOP op else SCANOP op)
            i <- i + 2
        elif c = '\'' then
            // `x'`: x in the previous loop iteration; the quotes become part of the name (`x''` two back)
            match last () with
            | ID name when i > 0 && src.[i - 1] <> ' ' && src.[i - 1] <> '\t'
                           && not (toks.Count > 1 && toks.[toks.Count - 2].tok = SYM ".") ->
                toks.[toks.Count - 1] <- { toks.[toks.Count - 1] with tok = ID(name + "'") }
                i <- i + 1
            | _ -> failAt tokLine tokCol "' (previous iteration) must directly follow a variable name: x', _', x''"
        elif c = '{' then (sym (if endsExpr () then "m{" else "{"); i <- i + 1)
        elif c = '~' && at 1 = '{' && endsExpr () then (sym "~{"; i <- i + 2)
        elif c = '~' then
            let j = skipWs (i + 1)
            failAt tokLine tokCol (if j > i + 1 && j < n && src.[j] = '{' then "write '~{' without a space: cond ~{ body }"
                                   else "'~' only starts a while loop: cond ~{ body }")
        elif c = '?' && at 1 = '{' then (sym "?{"; i <- i + 2)
        elif c = '?' && at 1 = '[' && ((endsExpr () && not (ternaryArray ())) || assignedFn ()) then (sym "?["; i <- i + 2)
        elif c = '[' then (sym (if endsExpr () then "f[" else "["); i <- i + 1)
        elif c = '%' && at 1 = '[' && not (endsExpr ()) then (sym "%["; i <- i + 2)
        else
            match symbols |> List.tryFind (fun s -> String.CompareOrdinal(src, i, s, 0, s.Length) = 0) with
            | Some s -> (sym s; i <- i + s.Length)
            | None ->
                // invisible characters (no-break space, form feed, zero-width space, ...) are shown by code point
                let r = match Rune.DecodeFromUtf16(src.AsSpan i) with | Buffers.OperationStatus.Done, r, _ -> r | _ -> Rune.ReplacementChar
                let code = $"U+{r.Value:X4}"
                let cat = Rune.GetUnicodeCategory r
                if Rune.IsWhiteSpace r then failAt tokLine tokCol $"unexpected whitespace character {code}: use a plain space"
                elif Rune.IsControl r || cat = Globalization.UnicodeCategory.Format then failAt tokLine tokCol $"unexpected invisible character {code}"
                elif r.Value > 127 then failAt tokLine tokCol $"unexpected character '{r}' ({code})"
                else failAt tokLine tokCol $"unexpected character '{c}'"
    mark ()
    if stack.Count > 0 then
        let o, l, c = defaultArg dedentClosed (stack.Peek())
        failAt l c $"'{opener o}' is never closed"
    term ()
    add EOF
    List.ofSeq toks
