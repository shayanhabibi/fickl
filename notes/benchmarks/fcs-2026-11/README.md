# Fickl and upstream FCS on the same input

The Fickl 0.13.0 toolchain is a .NET 10 host with an F# 11-generation compiler service. Both binaries measured here identify as FCS 43.14.200 and use FSharp.Core 11.0.200 (the upstream binaries carry a dev suffix). Replacing the SDK and replacing the incremental checker are separate decisions.

## Results

Median wall time in milliseconds and process-wide managed allocation in decimal MB, measured on Windows, Ryzen 9 9900X, SDK 10.0.115. Both runs used the same .NET 10 host, 64 files in a dependency chain, 20 declarations per file, and the slim InteractiveChecker entry point used by the CLI. Five fresh processes per binary alternated run order. Each process performed one cold check, six leaf edits, six signature-preserving root edits, and six root edits that changed the exported name of a declaration. All checks completed without compiler errors. JIT, GC, and machine load contribute to timing variability. Raw observations are in results.csv.

| Check | Fickl ms | Upstream ms | Fickl MB | Upstream MB |
| --- | ---: | ---: | ---: | ---: |
| Cold | 2220 | 2006 | 377.69 | 373.45 |
| Leaf implementation | 24 | 5.5 | 8.34 | 1.84 |
| Root implementation | 16 | 274.5 | 8.19 | 99.07 |
| Root signature | 367.5 | 184 | 106.44 | 94.24 |

Keep the incremental fork for dependency-heavy watch workloads. It reused dependents after signature-preserving root edits, saving 258.5 ms and about 91 MB per edit here. For a warm workload consisting solely of these root and leaf implementation edits, the medians imply a break-even at roughly one root edit per fourteen leaf edits. Public-signature changes cost the fork an extra 183.5 ms, so teams making frequent API edits cross that threshold later. These figures measure type checking only. They exclude project cracking, JS emission, plugin execution and filesystem watcher latency.

The Fickl source line has graph checking, signature cutoff, stable generated names and an explicit choice to preserve PrintfFormat interpolation lowering. Upstream brings newer checker fixes, including optional named attribute argument recovery and a resumable state machine correction. A future upgrade should benchmark those fixes on the fork, exercise the newer interpolation shape across targets, and retain the signature cutoff until a replacement matches this workload. The comparison between ed15eb445 and upstream's advertised base 66187a30 has 29 and 52 commits unique to the respective histories. The latter is the advertised base, not a reconstructed provenance claim about the upstream slim DLL.

## Reproduction

Extract lib/fcs from Fickl da587ffa1 and upstream Fable 9b00df16e into separate directories. The SHA-256 hashes of FSharp.Compiler.Service.dll were `f9ce9d7a4c729fbc78b0c408a930cf40cef1d2bc0de8a4727320fd3fac6ef3d5` for Fickl and `b3d9a323ec01cb6eb25171e870d8eb3ea02241c18bb66b9dbc1dd670916523f1` for upstream. Fickl's binary reports 79c9e851 in its product version, while the vendoring commit records ed15eb445. The measurements used the checked-in DLLs.

From a scratch copy of this directory, use the repository global.json. Build each against its own FSharp.Core and compiler service. Run both output DLLs from the same working directory sequentially. The harness creates its generated sources under input.

```powershell
dotnet build bench.fsproj -t:Rebuild -p:FcsDir=C:/bench/fork -o out-fork
dotnet build bench.fsproj -t:Rebuild -p:FcsDir=C:/bench/upstream -o out-upstream
dotnet out-fork/bench.dll
dotnet out-upstream/bench.dll
```
