# Control Flow Flattening

<span class="md-tag tag-on">On by default</span>

`control-flow` turns a method body into a dispatch loop. Each top-level statement becomes a numbered block, and the loop jumps between blocks using state variables, so the original order of statements is no longer visible in the source. Blocks that never run are mixed in.

## Example

Output of `--enable control-flow --seed 1337 --format-output`.

Before:

```csharp
public static int Fee(int amount)
{
    int fee = amount / 20;
    if (fee < 2)
        fee = 2;
    else
        fee = fee + 1;
    return fee;
}
```

After:

```csharp
public static int Fee(int amount)
{
    int fee = default(int);
    int _xKUPPOnC = 1692526064;
    int _rAtwtAYs = 1811598064;
    for (; (_xKUPPOnC ^ _rAtwtAYs) >= 0;)
    {
        if ((_xKUPPOnC ^ _rAtwtAYs) < 1809184579)
        {
            switch ((_xKUPPOnC ^ _rAtwtAYs))
            {
                case 253439744:
                    {
                        fee = amount / 20;
                        _rAtwtAYs ^= 2043547631;
                        _xKUPPOnC = 676384244 ^ _rAtwtAYs;
                        continue;
                    }

                case 676384244:
                    {
                        if (fee < 2)
                            fee = 2;
                        else
                            fee = fee + 1;
                        _rAtwtAYs ^= 232069662;
                        _xKUPPOnC = 2000079047 ^ _rAtwtAYs;
                        continue;
                    }

                default:
                    throw new global::System.InvalidOperationException();
            }
        }
        else
        {
            switch ((_xKUPPOnC ^ _rAtwtAYs))
            {
                case 1809184579:
                    {
                        _rAtwtAYs ^= 992071159;
                        _xKUPPOnC = 1809184579 ^ _rAtwtAYs;
                        continue;
                    }

                case 2062126174:
                    {
                        _rAtwtAYs ^= 222183806;
                        _xKUPPOnC = 2000079047 ^ _rAtwtAYs;
                        continue;
                    }

                case 2000079047:
                    {
                        return fee;
                    }

                default:
                    throw new global::System.InvalidOperationException();
            }
        }
    }

    throw new global::System.InvalidOperationException();
}
```

The blocks run in the order 253439744, 676384244, 2000079047. Blocks 1809184579 and 2062126174 are never reached. The local `fee` is moved to the top so every block can see it.

## Options

| Option | Default | Description |
|---|---|---|
| `--control-flow-basic-blocks` | off | Also breaks conditionals and loops into blocks, instead of only top-level statements |
| `--control-flow-max-blocks` | 128 | Maximum blocks per method with `--control-flow-basic-blocks` (8-1024) |
| `--control-flow-dispatcher` | `mixed` | How the dispatcher selects a block: `mixed`, `switch` or `ifelse` |
| `--control-flow-depth` | 2 | Maximum nesting depth of the dispatcher (1-4) |
| `--control-flow-state-variables` | 2 | Number of variables the state is split across (1-4) |
| `--control-flow-loop` | `mixed` | Loop form: `mixed`, `while`, `for` or `dowhile` |
| `--control-flow-condition` | `mixed` | Loop condition: `mixed`, `true`, `statenotequal` or `statenonnegative` |
| `--control-flow-suppress-warnings` | on | Suppresses the unreachable-code warning (CS0162) the pass introduces |

## Things to Know

- By default only top-level statements are split, so the original `if` in the example stays whole inside its block. `--control-flow-basic-blocks` breaks it up as well.
- Some methods are left as written, for example methods that return by reference or that share a pattern variable or `out var` between statements.
