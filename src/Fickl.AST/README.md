# Fickl.AST

The .NET compiler loads the published `Fable.AST` assembly and the native `Fickl.AST` assembly. An existing Fable plugin keeps its assembly reference and receives its usual `Fable.PluginHelper`, file, member and expression. A plugin that references `Fickl.AST` can also inspect the native metadata.

* **Union cases** implement the upstream interface on the native object. Use `Fickl.AST.UnionCase.compiledValue` or `attributes` on a case returned by the plugin helper. A case implemented by a legacy plugin has no native metadata.
* **Files** expose the original declaration list to legacy plugins. F# abbreviations have no declaration in upstream Fable. Fickl stores them as native `TypeAliasDecl` records alongside that list. `File.collectDeclarations` visits aliases and executable declarations in source order. `File.mapDeclarations` preserves alias positions when a transform replaces a declaration, and `File.prependDeclarations` shifts them when declaration generation inserts a prefix.

When extending an upstream interface, put the new members in this assembly and implement both views on one object. For a closed record or union, add the new shape at the smallest enclosing native node that can retain the shared children. Define what a legacy plugin observes, and carry the native data through rewrites. Introduce conversion at a plugin callback only when its arguments actually require a different representation. Keep the shared expression tree on the direct path.

`src/fable-standalone/src/Fable.Standalone.fsproj` compiles both ASTs from source for the browser. When updating the NuGet dependency, align the standalone legacy sources in `src/Fable.AST` with that upstream version. Link new native source files into the standalone project. The compiler helper tests cover object identity and file rewrites. The integration plugin fixtures compile against published Fable packages.
