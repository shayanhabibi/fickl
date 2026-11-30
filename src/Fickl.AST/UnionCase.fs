namespace Fickl.AST

open Fable.AST.Fable

[<Struct; RequireQualifiedAccess>]
type CompiledValue =
    | Integer of intValue: int
    | Float of floatValue: float
    | Boolean of boolValue: bool

/// A native case is also its legacy plugin view. Both views share the fields and their types.
[<AbstractClass>]
type UnionCase() =
    abstract Name: string
    abstract FullName: string
    abstract CompiledName: string option
    abstract UnionCaseFields: Field list
    abstract Attributes: Attribute seq
    abstract CompiledValue: CompiledValue option

    interface Fable.AST.Fable.UnionCase with
        member this.Name = this.Name
        member this.FullName = this.FullName
        member this.CompiledName = this.CompiledName
        member this.UnionCaseFields = this.UnionCaseFields

[<RequireQualifiedAccess>]
module UnionCase =
    /// Third-party implementations of the Fable interface have no native metadata.
    let attributes (case: Fable.AST.Fable.UnionCase) =
        match case with
        | :? UnionCase as native -> native.Attributes
        | _ -> Seq.empty

    let compiledValue (case: Fable.AST.Fable.UnionCase) =
        match case with
        | :? UnionCase as native -> native.CompiledValue
        | _ -> None
