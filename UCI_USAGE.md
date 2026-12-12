# UCI Engine Usage Guide

## Building and Running

### GUI Mode (Development)
```bash
cd Chess-Challenge
dotnet run
```

### UCI Engine Mode
```bash
cd Chess-Challenge
dotnet run -- --uci
```

### Publishing a UCI Executable
Publish into its own folder under `builds/` (gitignored), named after the change being tested:
```bash
cd Chess-Challenge
dotnet publish -c Release -r win-x64 --self-contained false -p:UciBuild=true -o "../builds/<Feature Name>"
```
- `-p:UciBuild=true` makes the exe start in UCI mode with no arguments, so it can be dropped into any GUI or match runner.
  Without it, the exe opens the GUI unless launched with `--uci`.
- The folder gets `Chess-Challenge.exe`, `raylib.dll`, `resources/` and a `src/` snapshot of the engine code.
  `appsettings.json` is copied too but isn't used in UCI mode; delete it from the build folder.
- `--self-contained false` needs the .NET 10 runtime installed. Use `--self-contained true` for an exe that runs on machines without it (much larger).

## UCI Engine Usage

### Command Line Testing
```bash
cd Chess-Challenge
dotnet run -- --uci
```

Then type UCI commands:
```
uci
isready
position startpos moves e2e4 e7e5
go movetime 2000
quit
```

### Integration with Chess GUIs and Match Runners
- **UciBuild exe** (`builds/...`): point the GUI at `Chess-Challenge.exe`, no arguments needed.
- **Regular exe**: add the command line parameter `--uci` (Arena: Engines → Install New Engine → Command line parameters; cutechess-cli: `arg=--uci`; fastchess: `args=--uci`).

## Implementation Details

### Mode Detection (`Program.cs`)
- **UCI Mode**: exe built with `-p:UciBuild=true`, or launched with a `--uci` / `uci` argument
- **GUI Mode**: otherwise

### Strength
UCI mode always plays at `Expert` (full strength). Lower difficulties are GUI-only.

### Evaluation (NNUE)
`Expert` evaluates with an NNUE network: `resources/nnue.bin`, embedded in the exe, trained with `tools/NNUE-trainer`.
Easy/Medium/Hard (GUI only) keep the hand-crafted eval in `Evaluation.cs`.
If the network can't be loaded, the engine falls back to the hand-crafted eval and says so after `isready`
(`info string NNUE: ...`).

To use a newly trained net, copy its `quantised.bin` over `resources/nnue.bin` and rebuild,
or try it without rebuilding through the `EvalFile` option.

### Time Management
- `go wtime/btime [winc/binc]`: uses 1/40th of remaining time (max 5 s) plus 80% of the increment, with a small overrun allowance to finish an iteration
- `go movetime N`: thinks for N ms (minus a 25 ms safety margin)
- `go infinite`: searches until `stop`
- `stop`: ends the search immediately and reports the best move from the last completed depth
- `go depth N` is not implemented (ignored)

### Features Supported
- Position setup via FEN or moves
- Time controls (wtime, btime, winc, binc, movetime, infinite) and `stop`
- `info depth ... score ... nodes ... nps ... pv` after each completed depth
- Opening book (first 18 plies), transposition table
- `eval` (debug command, not UCI): prints the hand-crafted and NNUE evals of the current position (side to move's view)
  and checks the NNUE incremental updates against a full rebuild for every position up to 3 plies ahead

### UCI Options
| Option | Type | Default | Effect |
|---|---|---|---|
| `UseNNUE` | check | `true` | `false` switches to the hand-crafted eval, so one exe can play either eval |
| `EvalFile` | string | `<embedded>` | Path to a bullet `quantised.bin` of the same shape, (768 -> 256)x2 -> 1 SCReLU. `<embedded>` goes back to the built-in net |

For example, in cutechess-cli: `-engine cmd=Chess-Challenge.exe option.UseNNUE=false name=HCE`.

### Development Workflow
1. Develop and test in GUI mode: `dotnet run`
2. Test UCI mode: `dotnet run -- --uci`
3. All bot logic is in `src/Main Bot/`
4. Changes to MainBot.cs work in both modes
