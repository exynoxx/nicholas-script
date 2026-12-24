<h1 align="center">NS</h1>
<p align="center"><b>the fast golf language</b><br>
terse like a golf language · statically typed · compiled to native code via LLVM</p>

---

```ns
println:1..1000[!_%3|!_%5]/+                    # 233168          Project Euler #1
println:2..50[p=_; !2..p[!p%_]]                 # [2,3,5,7,11,…]  primes
println:1..11\*                                 # [1,2,6,24,…]    running factorials
println:(split:"the fast golf language"," ").sortby:{-#_}   # ["language",…]
1..101{println:!_%15?"FizzBuzz":!_%5?"Buzz":!_%3?"Fizz":_}
```

```ns
q xs = { #xs<2 => xs; p = xs@0; (q:xs[<p]) ++ xs[=p] ++ q:xs[>p] }   # quicksort
```

No type annotations, yet every expression is typed at compile time. `{}` maps, `[]` filters, `/` folds, `\` scans,
and they fuse into a single loop. Memory is reference counted; there is no GC.

**[Learn NS in Y minutes](#learn-ns-in-y-minutes)** · **[Syntax tour (slides)](docs/ns-syntax-tour.pdf)** · **[Language spec](src/SPEC.md)** · **[Examples](src/examples)**: Dijkstra, BFS, SHA-512, top-k, quicksort, …

## Install

Needs the .NET 10 SDK and clang.

```shell
dotnet publish src -c Release -o ~/.local/share/ns && ln -sf ~/.local/share/ns/ns ~/.local/bin/ns
```

Windows (built from any OS; the target machine needs [LLVM's clang](https://github.com/llvm/llvm-project/releases)
with the MSVC build tools or Windows SDK on `PATH`):

```shell
dotnet publish src -c Release -r win-x64 --self-contained -p:PublishAot=false -p:PublishSingleFile=true -o dist/win-x64
```

```shell
ns prog.ns                 # compile and run
ns build prog.ns -o prog   # native binary
ns ll --pure prog.ns       # self-contained LLVM IR
ns help                    # all commands, incl. dumps of every compiler stage
```

## Speed

Best of 3 runs in seconds, with all three languages measured in the same session.

| problem | Rust | NS | Python | vs Rust | vs Python |
|---|--:|--:|--:|--:|--:|
| primes_sieve | 0.064 | 0.139 | 0.616 | 2.2× slower | 4.4× faster |
| primes_trial | 0.035 | 0.050 | 0.795 | 1.4× slower | 15.9× faster |
| collatz | 0.408 | 0.430 | 71.718 | 1.1× slower | 166.8× faster |
| pipeline | 0.201 | 0.266 | 20.510 | 1.3× slower | 77.1× faster |
| hashcount | 0.104 | 0.116 | 2.869 | 1.1× slower | 24.7× faster |
| fib | 0.338 | 0.284 | 15.567 | 1.2× faster | 54.8× faster |
| dijkstra | 0.222 | 0.618 | 6.382 | 2.8× slower | 10.3× faster |
| dfs | 0.785 | 1.237 | 4.347 | 1.6× slower | 3.5× faster |

Sources and runner: [`src/bench`](src/bench).

## Learn NS in Y minutes

Save the code below as `learnns.ns` and run it with `ns learnns.ns`. Every
`# =>` comment is the line it prints.

```ns
# Single-line comments start with "# " (hash, then a space).
# A "#" glued to something else is the length operator, so mind the space:
# "####" banners are not comments.

# ==================================================
# 1. Primitives and operators
# ==================================================

# Four primitive types: int (64-bit), float (64-bit), string, bool.
# You never write a type. Every expression still has one, fixed at compile time.
println:42                  # => 42
println:3.14                # => 3.14
println:"hello"             # => hello
println:T                   # => T    (true)
println:F                   # => F    (false)

# Calling a function is "name:args". Arguments run to the end of the statement,
# or without a space after the ":" to the first operator with spaces around it.
println:1+2*3               # => 7
println: 1+2 * 3            # => 9      (an operator without spaces binds tighter than one with)
println:2^^10               # => 1024   (power is ^^, since ^ is xor)
println:7/2                 # => 3
println:-7/2                # => -4     (integer / and % are floor division)
println:-7%2                # => 1
println:7.0/2               # => 3.5

# Comparison: = is equality, != is not-equal.
println:1=1                 # => T
println:1!=1                # => F
println:2<3                 # => T

# ! is "not". It binds looser than comparison, like Python's not.
println:!1=2                # => T      (!(1=2))
println:!0                  # => T

# & | ^ are logic on bools and bitwise on ints.
println:T&F                 # => F
println:6&3                 # => 2
println:6|3                 # => 7
println:6^3                 # => 5
println:1<<4                # => 16
println:0xff                # => 255
println:0b101               # => 5

# ==================================================
# 2. The left operand wins
# ==================================================

# There are no type errors between primitives. Instead, for any binary
# operator the LEFT operand's type is the result type, and the right
# operand is converted to it.
println:"1"+1               # => 11     (int -> string, then concatenate)
println:1+"1"               # => 2      (string -> int, then add)
println:1+2.7               # => 3      (float -> int truncates)
println:1.0+2               # => 3.0
println:"ab"**3             # => ababab  (** repeats)
println:"9 lives"+0         # => 9 lives0
println:0+"9 lives"         # => 9      (strtol-style: longest valid prefix)

# Explicit casts are just functions named after the type.
println:int:"42"+1          # => 421    (no spaced operator: int:("42"+1))
println: int:"42" + 1       # => 43     (a spaced operator ends the arguments of int:)
println:(int:"42")+1        # => 43
println:str:3.5             # => 3.5
println:bool:0              # => F

# ==================================================
# 3. Variables and statements
# ==================================================

# A variable's type is set by its first assignment.
x = 5
x = "12"                  # converted to int, x is still an int
println:x+1                 # => 13

# Several statements on one line: separate them with ;
a = 1; b = 2; println:a+b   # => 3

# Swap with parallel assignment.
a,b = b,a
println:"{a} {b}"           # => 2 1    ({expr} inside a string interpolates)

# Compound assignment works for every operator.
x += 1; x *= 2; x ^^= 2
println:x                   # => 676

# A line ending in an operator or comma keeps going onto an indented line.
t = 1 +
  2
println:t                   # => 3

# ==================================================
# 4. Arrays and ranges
# ==================================================

xs = [3,1,4,1,5]
println:xs                  # => [3,1,4,1,5]
println:#xs                 # => 5      (# is length)
println:xs@0                # => 3      (@ indexes)
println:xs@-1               # => 5      (negative counts from the end)
println:xs@1..3             # => [1,4]  (slice)
xs@0 = 9                  # set an element
println:xs++[2,6]           # => [9,1,4,1,5,2,6]   (concatenate)
println:xs++7               # => [9,1,4,1,5,7]     (append)

# Ranges exclude the end. The end may be arithmetic.
println:1..5                # => [1,2,3,4]
println:0..5-1              # => [0,1,2,3]
println:0..xs               # => [0,1,2,3,4]   (an array as the end means its length)
println:[0]**4              # => [0,0,0,0]   (** repeats)
println:[2,3]**2            # => [2,3,2,3]

# Arithmetic broadcasts over arrays.
println:[1,2,3]*2           # => [2,4,6]
println:[1,2,3]+[10,20,30]  # => [11,22,33]
println:[0]*4               # => [0]     (* never repeats)

# Arrays and strings are values: assignment copies.
ys = xs; ys@0 = 0
println:xs@0                # => 9

# ==================================================
# 5. Blocks: map, filter, fold, scan, sort
# ==================================================

# A block is code in {}. Inside it, _ is the current element and bare @ is
# the current index. Five postfix operators take a block:
println:1..6{_*_}           # => [1,4,9,16,25]     x{...}  map
println:1..10[_%3=0]        # => [3,6,9]           x[...]  filter
println:1..6/{$+_}          # => 15                x/{...} fold, $ is the accumulator
println:1..6\{$+_}          # => [1,3,6,10,15]     x\{...} scan (running fold)
println:[3,1,2]${-_}        # => [3,2,1]           x${...} sort by key (stable)
println:"abc"{"{@}{_}"}     # => ["0a","1b","2c"]

# An int in front of a block counts from 0: n{...} is 0..n{...}.
println:5{_*_}              # => [0,1,4,9,16]
println:5/+                 # => 10

# A body that starts with an operator gets _ filled in on the left.
println:1..6{*10}           # => [10,20,30,40,50]
println:1..10[>6]           # => [7,8,9]

# A body that is just a function name calls it on _.
println:["1","22"]{int}+1   # => [2,23]

# With pairs or tuples as elements, _1 _2 ... destructure them.
println:[1,4,9,16].pairwise{_2-_1}       # => [3,5,7]
println:(zip:[1,2],[3,4]){_1*_2}         # => [3,8]

# x' is x one iteration back (x'' two back): the type's zero before that.
println:[3,5,9,10]{_-_'}                 # => [3,2,4,1]

# Sorting is a chain step: later blocks see the sorted order. On a map, _ is a
# (key, value) tuple.
println:["bb","a","ccc"]${#_}{upper}     # => ["A","BB","CCC"]
println:["a"->3,"b"->1]${_2}{_1}         # => ["b","a"]

# take:n keeps the first n (take:-n the last n). After a map/filter chain the
# loop stops at n results, so this checks 15 numbers, not a billion:
println:(0..1000000000)[_%7=0].take:3    # => [0,7,14]
println:[5,6,7,8,9].take:-2              # => [8,9]

# Slices can be open-ended: x@..n from the start, x@i.. to the end.
println:[5,6,7,8,9]@..2                  # => [5,6]
println:[5,6,7,8,9]@-2..                 # => [8,9]

# Fold and scan also take a bare operator.
println:1..6/+              # => 15      sum
println:1..6/*              # => 120     product
println:[3,8,2]/>           # => 8       max
println:[3,8,2]/<           # => 2       min
println:1..6\*              # => [1,2,6,24,120]

# They chain, and the compiler fuses the chain into a single loop.
println:1..11[!_%2]{^^2}/+  # => 220     sum of squares of the evens

# A map is also a for-each loop.
1..4{println:_}             # => 1 / 2 / 3, one per line

# Strings act as arrays of one-character strings for these operators.
println:"hello"[!_="l"]     # => heo    (filtering a string gives a string)
println:"a b c"/" "         # => ["a","b","c"]   (str / str splits)
println:-"hello"            # => olleh  (unary - reverses a string)
println:#"hello"            # => 5

# Several tests in one filter sort the elements into buckets: each goes to the first
# test it passes. A last _ takes the rest; without it they are dropped.
lo, eq, hi = [3,5,9,1,4][<4, =4, >4]
println: (lo, eq, hi)                    # => ([3,1],[4],[5,9])
println: [3,5,9,1,4][%2=0, _]            # => [[4],[3,5,9,1]]

# name(a,b,c) = ..., with no space before the "(", names the parts of the tuples
# in every block written directly over it.
edge(u,v,w) = [(0,1,4),(0,2,1),(2,1,2)]
println: edge[u=0]{w}/+                  # => 5
println: edge${w}{"{u}->{v}"}            # => ["0->2","2->1","0->1"]

# An undefined letter in an index asks where a test holds: the result is the
# indexes, or the keys of a map. As a condition it means "anywhere?".
ps = [3,5,4,4,1,6]
println: ps@k%2 = 0                      # => [2,3,5]
println: ps@k > ps@(k+1)                 # => [1,3]     every drop
println: ["a"->1,"b"->5]@k > 3           # => ["b"]
println: ps@k > 9 ? "some" : "none"      # => none

# ==================================================
# 6. Control flow
# ==================================================

# The ternary is the if/else.
n = 15
println: n%2 ? "odd" : "even"                       # => odd
n>10 ? println:"big"                                # => big   (no else: runs only when true)
println:!n%15?"FizzBuzz":!n%5?"Buzz":!n%3?"Fizz":n  # => FizzBuzz

# Parentheses with ";" inside group statements; the value is the last one.
a = 0; b = 0
n>10 ? (a = 1; b = 2) : 0
println:"{a} {b}"           # => 1 2

# "cond ~{ body }" is a while loop. cond is re-checked before every pass.
n = 27; c = 0
n>1 ~{
  n = n%2 ? 3*n+1 : n/2
  c += 1
}
println:c                   # => 111   (Collatz steps for 27)

# Arrows: "test => value" inside ( ) or { }. The first test that holds gives the value; the last line is the default.
n = 3
println:(n=1 => "one"; n=2, n=3 => "few"; n>9 => "big"; "some")   # => few
# In a block, a leading comparison tests _ and a bare literal compares _ with it.
println:[95,85,10]{ >=90 => "A"; >=80 => "B"; "C" }   # => ["A","B","C"]
println:[1,2,3]{ 2 => "two"; "-" }                     # => ["-","two","-"]
# In a function body an arrow is an early return.
sign x = { x<0 => -1; x=0 => 0; 1 }
println:sign:-4                                        # => -1
# ?[ ] keeps the elements matching an arm.
println: [1,2,5,9,12] ?[ 1, 2; >8 ]                    # => [1,2,9,12]

# ==================================================
# 7. Functions
# ==================================================

# A function is a block in a variable. One argument is _, more are _1, _2, ...
sq = {_*_}
add = {_1+_2}
println:sq:7                # => 49
println:add:3,4             # => 7

# x.f is the same as f:x, which makes pipelines read left to right.
println:5.sq                # => 25
[5,3,8].sort.println        # => [3,5,8]

# Parameters can also be named, F#-style. A { } body holds several statements.
hyp a b = a*a + b*b
println:hyp:3,4             # => 25
scale k xs = xs{_*k}        # named params are visible in inner blocks
println:scale:2,[1,2,3]     # => [2,4,6]
mean xs = {
  s = xs/+
  s / #xs
}
println:mean:[2,4,9]        # => 5

# The last expression in a block is its value. Blocks may recurse.
fib = {_<2 ? _ : fib:_-1 + fib:_-2}
println:fib:20              # => 6765

# Base cases come first; a parameter may carry a guard (< > <= >= != in).
fb n<2 = n
fb n = fb:n-1 + fb:n-2
println:fb:20               # => 6765

# A base case can also be a literal, or take a tuple, an array or a string apart.
# They are tried in order, and the definition comes last.
fact 0 = 1
fact n = n * fact:n-1
println:fact:10             # => 3628800
area ("square", a) = a*a
area ("circle", r) = 3*r*r
area (_, x) = x
println:area:("square",5)   # => 25
total [] = 0
total [a] = a
total xs = xs@0 + total:xs@1..
println:total:[1,2,3]       # => 6
step "noop" = 0
step "addx {n:int}" = n     # {n:int} is a hole, converted to int
step s = -1
println:["noop","addx 7","?"]{step}      # => [0,7,-1]

# memo caches the results: each n is computed once, so this is instant.
memo mfib n<2 = n
mfib n = mfib:n-1 + mfib:n-2
println:mfib:90             # => 2880067194370816120

# once runs the body one time per argument; a repeated call does nothing and gives
# the type's zero. That makes a graph search without a visited set.
net = [[1,2],[3],[3],[0]]
once reach n = 1 + net@n{reach}.sum
println:reach:0             # => 4      nodes reachable from 0, despite the cycle

# x%{...} is the same idea as a map: elements seen before are skipped.
println:[3,1,3,2,1]%{*10}   # => [30,10,20]

# Blocks capture variables by reference.
s = 0
[1,2,3]{s += _}
println:s                   # => 6

# No parameter types: each call site gets its own compiled version.
println:sq:1.5              # => 2.25

# Quicksort in one line.
q xs = { #xs<2 => xs; p = xs@0; (q:xs[<p]) ++ xs[=p] ++ q:xs[>p] }
println:q:[3,6,1,8,2,9,2]   # => [1,2,2,3,6,8,9]

# ==================================================
# 8. Tuples
# ==================================================

tu = (1,"a",2.5)          # up to 9 elements of any types, immutable
println:tu@1                # => a
i,w,f = tu                # destructure
println:"{i}{w}"            # => 1a
println:(1,"b")<(1,"c")     # => T    (lexicographic compare)
k,v = tuple2:split:"k=v","="  # first 2 array elements as a tuple
println:v                   # => v

# ==================================================
# 9. Maps, sets, queues
# ==================================================

# Hash map. Reading a missing key is a runtime error unless `m ?? d` gave the map a default.
m = ["a"->1, "b"->2]
m@"c" = 3
println:m@"a"               # => 1
println:(m ?? 0)@"zzz"      # => 0
println:m@?"b"              # => T    (@? is "contains")
m -= "b"
println:#m                  # => 2
m@"z" ??= 9                 # insert only when missing (also m ??= ("z", 9))
?? println:[1,2]@5          # ?? stmt: skipped if it fails at runtime (index out of range here)
# coll ** 0 (or ** F) empties a map, set or queue in place: m ** F

# Empty literals get their type from the first use.
cnt = [->] ?? 0                      # missing keys read as 0
"mississippi"{cnt@_ += 1}
println:cnt.keys.sort{"{_}{cnt@_}"}.join:" "   # => i4 m1 p2 s4

# In a map block, _ is the value and @ is the key.
println:cnt[>3].keys.sort   # => ["i","s"]

# Hash set.
st = %[1,2,3]
st += 4
println:st@?4               # => T
println:#(st & %[2,4,9])    # => 2   (& | - are intersect, union, difference)

# FIFO queue.
qu = Q[1,2]
qu += 3
println:qu.pop              # => 1
println:#qu                 # => 2

# Priority queue (min-heap). Tuples order by their first element.
pq = PQ[(5,"e"),(1,"a")]
pq += (3,"c")
d,w = pq.pop
println:w                   # => a
pq{ println:_ }             # => c / e   (a block over a queue pops until it is empty;
                            #    on a PQ of tuples @ = the priority, _ = the rest)

# Worklist loop: the body may push onto the queue it drains (BFS, Dijkstra).
g = [[1,2],[3],[3],[]]
seen = %[0]; wl = Q[0]
println:wl{ u = _; g@u[!(seen@?_)]{ seen += _; wl += _ }; u }   # => [0,1,2,3]

# Maps, sets and queues are references: assignment shares them.
m2 = m; m2@"z" = 26
println:m@"z"               # => 26

# ==================================================
# 10. Standard library
# ==================================================

println:split:"a b c"," "           # => ["a","b","c"]
println:["x","y"].join:"-"          # => x-y
println:upper:"hi"                  # => HI
println:replace:"a-b","-","+"       # => a+b
println:ord:"a"                     # => 97
println:chr:98                      # => b
println:"hello"@?"ll"               # => T
println:[3,1,2].rev                 # => [2,1,3]
println:uniq:[3,1,3,2]              # => [3,1,2]
println:zip:[1,2],["a","b"]         # => [(1,"a"),(2,"b")]
println:sortby:["ccc","a","bb"],{#_}  # => ["a","bb","ccc"]
println:max:4,9                     # => 9
println:sqrt:16.0                   # => 4.0
println:gcd:84,36                   # => 12
println:hex:255                     # => 0xff
println:"hello".starts:"he"         # => T   (also: ends)
println:nums:"x=10, y=-3"           # => [10,-3]   every integer in a string
println:pairwise:[1,2,3]            # => [(1,2),(2,3)]
println:flatten:[[1,2],[3]]         # => [1,2,3]

# Input: read gets one line of stdin ("" at EOF), lines gets all of them.
#   n = int:read
#   ls = lines
#   s = read:"f.txt"     whole file; lines:"f.txt" gives its lines
# Other files: import "lib.ns" splices one in (each file only once).
# Run with --debug to print every assignment as "line: name = value".
# Run with -s to turn spacing off: whitespace then never affects precedence.
```
