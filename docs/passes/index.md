# Passes

A pass is one transformation that RoX applies to a solution. Passes run in the order of the table below. Eight are on by default; the rest are enabled with `--enable` (see [Selecting Passes](../usage_guide.md#selecting-passes)).

| Order | Pass | Default | Description |
|---:|---|:---:|---|
| 1 | [`fix-unbraced`](fix-unbraced.md) | on | Adds braces to `if` and `else` bodies so later passes can insert statements |
| 2 | [`asm-info`](asm-info.md) | on | Randomizes assembly metadata such as title, company and file version |
| 3 | [`vm`](vm.md) | | Compiles method bodies to bytecode run by a generated interpreter |
| 4 | [`pinvoke`](pinvoke.md) | on | Replaces `[DllImport]` declarations with delegates resolved at run time |
| 5 | [`method-mux`](method-mux.md) | | Merges same-shaped private methods into one method with a selector |
| 6 | [`delegate-proxy`](delegate-proxy.md) | on | Routes method and constructor calls through generated delegates |
| 7 | [`coordinated-state`](coordinated-state.md) | | Ties string and integer decoding to a method's control flow state |
| 8 | [`runtime-arithmetic`](runtime-arithmetic.md) | | Replaces 32-bit integer arithmetic with calls to generated helpers |
| 9 | [`encoded-locals`](encoded-locals.md) | | Keeps selected `uint` locals in an encoded form between uses |
| 10 | [`string-encrypt`](string-encrypt.md) | on | Encrypts string literals and decrypts them at run time |
| 11 | [`const-encode`](const-encode.md) | on | Replaces numeric literals with values rebuilt at run time |
| 12 | [`opaque-pred`](opaque-pred.md) | | Wraps statements in always-true conditions with dead branches |
| 13 | [`control-flow`](control-flow.md) | on | Flattens method bodies into dispatch loops |
| 14 | [`ns-flatten`](ns-flatten.md) | | Moves every type into one randomly named namespace |
| 15 | [`rename`](rename.md) | on | Renames symbols, keeping names that outside code depends on |

The passes that generate helper code run first, so the helpers are themselves encrypted, flattened and renamed by the passes after them. Each pass page shows that pass alone so its effect can be read; in a normal run the passes stack, and the result is much harder to follow than any single example.

Every pass leaves code alone when it cannot show that a rewrite is safe. It is normal for a pass to transform only part of a code base.

## About the Examples

Every "after" block on the pass pages is real RoX output for the program in [samples/examples](https://github.com/jackullrich/RoX/tree/master/samples/examples), produced with that pass alone and the options shown on its page. Another seed gives different names and constants in the same shapes.

## About Probabilities

Many passes have a **probability** option: the chance, from 0 to 100, that an eligible site is rewritten. Lower it to trade protection for speed and output size.
