module Fable.Tests.Compiler.CompilerHelpers

open Fable.Core
open Util.Testing
open Fable.Tests.Compiler.Util
open Fable.Tests.Compiler.Util.Compiler

open System
open System.Reflection
open Fable
open Fable.Transforms

/// Every warning code `WarningCodes` can emit, read from the module itself so that this test
/// has no list of its own to fall out of date.
let private codesTheRegistryCanProduce () =
    let flags = BindingFlags.Public ||| BindingFlags.Static
    let moduleType = typeof<Fable.Transforms.State.LogEntry>.Assembly.GetType("Fable.Transforms.WarningCodes")
    let codeOf (pair: obj) = fst (pair :?> string * string)

    // The parameterised warnings interpolate their argument into the message, never into the
    // code, so anything of the right type will do.
    let throwaway (p: ParameterInfo) =
        if p.ParameterType = typeof<string> then box ""
        elif p.ParameterType.IsValueType then Activator.CreateInstance p.ParameterType
        else null

    // A warning is anything shaped `string * string`: plain ones compile to static properties,
    // parameterised ones to static methods. Nothing else in the module has that shape.
    let fromValues =
        moduleType.GetProperties(flags)
        |> Array.filter (fun p -> p.PropertyType = typeof<string * string>)
        |> Array.map (fun p -> codeOf (p.GetValue(null)))

    let fromFactories =
        moduleType.GetMethods(flags)
        |> Array.filter (fun m -> not m.IsSpecialName && m.ReturnType = typeof<string * string>)
        |> Array.map (fun m -> codeOf (m.Invoke(null, m.GetParameters() |> Array.map throwaway)))

    Set.ofArray (Array.append fromValues fromFactories)

let tests =
    testList "Compiler Helpers" [
        testCase "Fable 5 plugins can resolve their AST assembly reference" <| fun _ ->
            let assembly = System.Reflection.Assembly.Load "Fable.AST, Version=5.1.0.0, Culture=neutral, PublicKeyToken=null"
            assembly.GetType("Fable.AST.Fable.Expr", throwOnError = true) |> equal typeof<Fable.AST.Fable.Expr>

        testCase "Native union case metadata shares its Fable plugin object" <| fun _ ->
            let compiled = Some(Fickl.AST.CompiledValue.Integer 42)
            let native =
                { new Fickl.AST.UnionCase() with
                    override _.Name = "A"
                    override _.FullName = "Test.A"
                    override _.CompiledName = None
                    override _.UnionCaseFields = []
                    override _.Attributes = Seq.empty
                    override _.CompiledValue = compiled
                }

            let legacy = native :> Fable.AST.Fable.UnionCase
            Object.ReferenceEquals(native, legacy) |> equal true
            Fickl.AST.UnionCase.compiledValue legacy |> equal compiled

            let pluginCase =
                { new Fable.AST.Fable.UnionCase with
                    member _.Name = "B"
                    member _.FullName = "Plugin.B"
                    member _.CompiledName = None
                    member _.UnionCaseFields = []
                }

            Fickl.AST.UnionCase.compiledValue pluginCase |> equal None
            Fickl.AST.UnionCase.attributes pluginCase |> Seq.isEmpty |> equal true

        testCase "Plugin rewrites preserve native aliases and share the executable declarations" <| fun _ ->
            let action body = Fable.AST.Fable.ActionDeclaration { Body = body; UsedNames = Set.empty }
            let source = action (Fable.AST.Fable.Value(Fable.AST.Fable.UnitConstant, None))
            let replacement = action (Fable.AST.Fable.Value(Fable.AST.Fable.StringConstant "changed", None))
            let alias name : Fickl.AST.TypeAliasDecl =
                { Name = name; TypeParameters = []; AliasedType = Fable.AST.Fable.String; IsPublic = true; XmlDoc = None }

            let declarations = [ source ]
            let file = Fickl.AST.File(declarations, Set.empty, [ 0, alias "A"; 0, alias "B"; 1, alias "C" ])
            let pluginFile = file :> Fable.AST.Fable.File
            Object.ReferenceEquals(file, pluginFile) |> equal true
            Object.ReferenceEquals(declarations, pluginFile.Declarations) |> equal true

            for invalid in [ [ -1 ]; [ 2 ]; [ 1; 0 ] ] do
                let aliases = invalid |> List.map (fun index -> index, alias "Invalid")
                let rejected =
                    try
                        Fickl.AST.File(declarations, Set.empty, aliases) |> ignore
                        false
                    with :? ArgumentException -> true
                equal true rejected

            let rewritten = Fickl.AST.File.mapDeclarations (fun _ -> replacement) pluginFile
            let render decl = [ if Object.ReferenceEquals(decl, replacement) then "rewritten" else "prefix" ]
            let renderFile f = Fickl.AST.File.collectDeclarations render (fun a -> [ a.Name ]) f
            renderFile rewritten |> equal [ "A"; "B"; "rewritten"; "C" ]
            Fickl.AST.File.prependDeclarations [ source ] Set.empty rewritten
            |> renderFile |> equal [ "prefix"; "A"; "B"; "rewritten"; "C" ]
            Fickl.AST.File([], Set.empty, [ 0, alias "Only" ]) |> renderFile |> equal [ "Only" ]
            Fable.AST.Fable.File(declarations) |> renderFile |> equal [ "prefix" ]

        // The goal of this test is to act as a safe guard for us, so we remember to add
        // warning code to the knownCodes list.
        testCase "knownCodes lists every warning the registry can produce" <| fun _ ->
            // Forgetting to add a code is otherwise silent until somebody writes a directive for
            // it and gets told it's a typo - the one thing knownCodes exists to prevent.
            let produced = codesTheRegistryCanProduce ()

            // Guards against the reflection above quietly finding nothing, which would make every
            // assertion below pass for the wrong reason.
            if Set.isEmpty produced then
                failwith "Found no warnings in WarningCodes - the reflection in this test has gone stale"

            let missing = Set.difference produced WarningCodes.knownCodes
            let stale = Set.difference WarningCodes.knownCodes produced

            if not (Set.isEmpty missing) || not (Set.isEmpty stale) then
                failwithf "knownCodes is out of sync. Missing: %A. Listed but unused: %A" missing stale

        testCase "isSuppressible splits the code bands at FABLE0100" <| fun _ ->
            // Directive warnings sit below the boundary and can never be silenced by a directive.
            WarningCodes.isSuppressible (Some "FABLE0001") |> equal false
            WarningCodes.isSuppressible (Some "FABLE0002") |> equal false
            WarningCodes.isSuppressible (Some "FABLE0003") |> equal false
            WarningCodes.isSuppressible (Some "FABLE0099") |> equal false
            WarningCodes.isSuppressible (Some "FABLE0100") |> equal true
            WarningCodes.isSuppressible (Some "FABLE9999") |> equal true
            // A warning with no code at all is still caught by a bare `// fable-disable-line`.
            WarningCodes.isSuppressible None |> equal true

        // fickl: two compilations for different targets can run in one process, each on its own threads (#398).
        // Both run on threads of their own here, so the test leaves no language behind for the tests after it.
        testCase "A compilation keeps its target language when another thread starts one for another target" <| fun _ ->
            let seen = ref Fable.JavaScript

            let first =
                Threading.Thread(fun () ->
                    Fable.Compiler.SetLanguageUnsafe Fable.TypeScript
                    let second = Threading.Thread(fun () -> Fable.Compiler.SetLanguageUnsafe Fable.JavaScript)
                    second.Start()
                    second.Join()
                    seen.Value <- Fable.Compiler.Language)

            first.Start()
            first.Join()
            seen.Value |> equal Fable.TypeScript

        testCase "expectedVersionMatchesActual works for same major version" <| fun _ ->
            Fable.CompilerExt.expectedVersionMatchesActual "5.0.0" "5.0.0" |> equal true
            Fable.CompilerExt.expectedVersionMatchesActual "5.0.0" "5.0.1" |> equal true
            Fable.CompilerExt.expectedVersionMatchesActual "5.1.0" "5.1.0" |> equal true

        testCase "expectedVersionMatchesActual works if actual version is higher than expected version" <| fun _ ->
            Fable.CompilerExt.expectedVersionMatchesActual "4.0.0" "5.0.0" |> equal true
            Fable.CompilerExt.expectedVersionMatchesActual "4.0.0" "5.0.1" |> equal true
            Fable.CompilerExt.expectedVersionMatchesActual "4.0.0" "5.1.0" |> equal true

        testCase "expectedVersionMatchesActual reject if actual version is lower than expected version" <| fun _ ->
            Fable.CompilerExt.expectedVersionMatchesActual "4.0.0" "3.0.0" |> equal false
            Fable.CompilerExt.expectedVersionMatchesActual "4.0.1" "3.0.0" |> equal false
            Fable.CompilerExt.expectedVersionMatchesActual "4.1.0" "3.0.0" |> equal false
    ]
