# Upstream Fable FCS and Ranvier.AutoComplete 0.1.8

The upstream DLL came from Fable `9b00df16e` (`lib/fcs`). The Ranvier DLL came directly from the [published 0.1.8 tool](https://github.com/ranvier-org/ranvier-fsharp/releases/tag/ranvierautocomplete-v0.1.8). Its product version is `43.14.200+8874711312842d4e9f827bf2382ca378b775768c` and its SHA-256 is `ae2b03e6a4732313f50eb8ccd4bbf5b35e2b9a9d89dbbdd3f016b014b113a87b`. The upstream SHA-256 is `b3d9a323ec01cb6eb25171e870d8eb3ea02241c18bb66b9dbc1dd670916523f1`.

| Workload | Upstream median ms | Ranvier median ms | Upstream allocated MB | Ranvier allocated MB |
| --- | ---: | ---: | ---: | ---: |
| Cold compiler check | 1,811 | 1,870 | 373.60 | 384.87 |
| Leaf implementation edit | 4 | 14 | 1.84 | 9.04 |
| Root implementation edit | 228.5 | 13 | 99.15 | 8.89 |
| Root signature change | 169.5 | 259 | 94.81 | 107.61 |
| Warm single-declaration editor edit | 40.11 | 17.46 | 14.95 | 14.02 |

The compiler rows rerun the [same slim-checker harness](../Program.fs) against both binaries. It checks 64 files in a chain with 20 declarations per file. Editing a file body changes all 20 constants while preserving the signature. For the root signature workload the harness also adds or renames a public binding. The root implementation edit saved 215.5 ms with Ranvier. Upstream saved 10 ms on a leaf edit and 89.5 ms when the root signature changed.

The editor row measures one integer constant changing inside a single function in a file with 200 independent functions. It compares upstream `ParseAndCheckFileInProject` with Ranvier's public `ProjectGraph.SetText` and settled `Diagnostics` after promotion to declaration mode. Each process introduced an undefined symbol and verified that the diagnostic appeared and cleared before timing the valid edits. Both sides received the same source, used the same .NET runtime references, and included the cost of fetching diagnostics. Text construction, disk writes, project loading, promotion, LSP transport and UI latency are outside the timed region.

Five fresh processes per binary ran sequentially in alternating order on Windows, Ryzen 9 9900X, using SDK 10.0.115 and .NET 10.0.15. There are five cold samples, 30 per compiler edit workload, and 100 editor edits per binary. Allocation is process-wide managed allocation in decimal MB. The [raw samples](results.csv) include each trial. These synthetic workloads establish where the trade-off changes. Actual Fickl watch time also includes lowering, plugins and emission.

## Reproduction

Extract the upstream DLL directory and the tool package's `tools/net10.0/any` directory separately. Build the parent `bench.fsproj` twice following its [instructions](../README.md), using each directory as `FcsDir`. For the editor comparison run these commands from a scratch copy using the repository's `global.json`.

```powershell
dotnet build editor.fsproj -t:Rebuild -p:Editor=upstream -p:FcsDir=C:/bench/upstream -o out-upstream
dotnet build editor.fsproj -t:Rebuild -p:Editor=ranvier -p:FcsDir=C:/bench/ranvier/tools/net10.0/any -o out-ranvier
dotnet out-upstream/editor.dll
dotnet out-ranvier/editor.dll
```
