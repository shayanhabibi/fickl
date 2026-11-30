namespace Fickl.AST

open Fable.AST.Fable

type TypeAliasDecl =
    {
        Name: string
        TypeParameters: Type list
        AliasedType: Type
        IsPublic: bool
        XmlDoc: string option
    }

/// Type-only declarations sit between legacy declarations. Position zero precedes the first one.
/// Plugins see the shared executable declarations, including their original expression objects.
type File private (declarations, usedRootNames, typeAliases: (int * TypeAliasDecl) list, knownLayout) =
    inherit Fable.AST.Fable.File(declarations, usedRootNames)

    do
        if not knownLayout && not typeAliases.IsEmpty then
            let count = List.length declarations
            let mutable previous = 0

            for index, _ in typeAliases do
                if index < previous || index > count then
                    invalidArg
                        (nameof typeAliases)
                        "Alias positions must be ordered and between zero and the declaration count."

                previous <- index

    new(declarations, usedRootNames, typeAliases) = File(declarations, usedRootNames, typeAliases, false)

    member _.TypeAliases = typeAliases

    static member internal WithKnownLayout(declarations, usedRootNames, typeAliases) =
        File(declarations, usedRootNames, typeAliases, true)

[<RequireQualifiedAccess>]
module File =
    let typeAliases (file: Fable.AST.Fable.File) =
        match file with
        | :? File as native -> native.TypeAliases
        | _ -> []

    let mapDeclarations transform (file: Fable.AST.Fable.File) =
        File.WithKnownLayout(List.map transform file.Declarations, file.UsedNamesInRootScope, typeAliases file)

    let prependDeclarations prefix usedRootNames (file: Fable.AST.Fable.File) =
        let count = List.length prefix

        let aliases =
            if count = 0 then
                typeAliases file
            else
                typeAliases file |> List.map (fun (index, alias) -> index + count, alias)

        File.WithKnownLayout(prefix @ file.Declarations, usedRootNames, aliases)

    /// Visit both declaration shapes in source order, including aliases at the end of a file.
    let collectDeclarations emit (emitAlias: TypeAliasDecl -> 'T list) (file: Fable.AST.Fable.File) =
        match typeAliases file with
        | [] -> List.collect emit file.Declarations
        | aliases ->
            let output = System.Collections.Generic.List<'T>()
            let mutable pending = aliases
            let mutable index = 0

            let emitAliases () =
                while not pending.IsEmpty && fst pending.Head = index do
                    output.AddRange(emitAlias (snd pending.Head))
                    pending <- pending.Tail

            for decl in file.Declarations do
                emitAliases ()
                output.AddRange(emit decl)
                index <- index + 1

            emitAliases ()
            List.ofSeq output
