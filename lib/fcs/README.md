# FSharp.Compiler.Service

Fickl vendors the net10.0 Release build of Ranvier’s FCS at [426b465f56](https://github.com/shayanhabibi/fickle-fsharp/commit/426b465f56762273d352eb846e2909be4abe0ac9). This revision merges upstream Fable FCS at e03c6ce7f1 into the Ranvier declaration checker. The service DLL has SHA-256 `0ed302bd12cfa5eaa72fd034ec948236cf5749ad35dccd0101c28eccba68ed4b`.

Regenerate the binaries from the Fickl checkout with:

```sh
dotnet run --project src/Fickl.Build -- fcs-fork
```

The command fetches the pinned revision into a missing sibling checkout. When supplying an existing checkout with `--repo`, check out the desired revision first. Regeneration uses the FCS checkout’s SDK 11 to build the tools and service for .NET 10. Fickl itself builds with its own SDK 10 pin and consumes the vendored assembly, dependency manifest, dependencies and XML documentation.
