# Upstream Fable sync for Fickl 0.13

Fickl base `da587ffa1`. Upstream reviewed through `9b00df16e`. The merge parent is `bbba1dd11`, immediately before the upstream FCS replacement. The subsequent task/cancellation (`4c9a619d3`) and generic option (`b7120c333`) changes were ported with their tests. On the next sync, account for these backports before merging later compiler-service commits.

| Overlap | Preferred behavior and reason |
| --- | --- |
| Option wrapping and inline Value | Use upstream handling of generic Some null and retain Fickl's strict-options representation when selected. Both modes must preserve observable option values. |
| Cancellation | Use upstream canceled-task and exception semantics. Keep Fickl AbortSignal bridging and disposal so existing JS callers can unregister and release linked sources. |
| Mutable struct field access | Use upstream value-copy semantics and one receiver dereference. Preserve Fickl symbol-based field typing. Applying both dereference implementations in sequence produced invalid generated access. |
| Loops and arrays | Capture mutable array bounds once to match F#. Keep Fickl's counted loop for other constant steps and its explicit bounds-check opt-out. Upstream can elide redundant internal library checks independently. |
| Integer conversions, regex and ranges | Prefer upstream's distinct Parse and F# conversion functions, empty regex groups, checked format validation and tie/range semantics. Keep Fickl decimal conversions, narrow and Int128 shift behavior, and strict-index TypeScript support. |
| Delegate overload names | Use length-prefixed parameter types where the strict suffix must disambiguate overloads. Preserve existing exported names on the legacy suffix path. |
| Incremental compilation | Test for unfinished compilations before reusing generated output. Keep Fickl's incremental graph, file timestamp checks, redirects, and cache rules. |
| Python generated names | Use upstream's deterministic context-local naming and remove the compile-server global counter reset. |
| FCS, SDK and interpolation | Use the resynced Ranvier FCS at `426b465f56` with Fickl’s existing .NET 10 SDK. The service preserves the PrintfFormat tree and ports upstream diagnostics for function-valued holes. The newer lowering and its compensating Fable transform (`fc54353af`) belong together. Retain the current analyzer toolchain for this sync. |

The [compiler-service comparison](benchmarks/fcs-2026-11/README.md) contains the measured trade-offs. The [native AST notes](../src/Fickl.AST/README.md) describe how to extend the compiler while retaining the published plugin types.

The [resync measurements](https://github.com/shayanhabibi/fickle-fsharp/tree/947f07ec29/fcs/benchmarks/upstream-sync-2026-11-30) compare the vendored DLL with upstream FCS and Ranvier.AutoComplete 0.1.8.
