namespace rec Fable.Transforms.FSharp2Fable

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open Fable
open Fable.Core
open Fable.AST
open Fable.Transforms
open Fable.Transforms.FSharp2Fable

module Extensions =
    let areParamTypesEqualWith typeEquals genArgs (args1: Fable.Type array) (args2: IList<IList<FSharpParameter>>) =
        // Not entirely sure why, but it seems members with a single unit argument sometimes have this parameter
        // and sometimes none, so just to be sure always remove single unit arguments
        let args2 =
            if args2.Count = 1 && args2[0].Count = 1 && Helpers.isUnit args2[0].[0].Type then
                [||]
            else
                args2 |> Seq.concat |> Seq.toArray

        if args1.Length = args2.Length then
            let args2 = args2 |> Array.map (fun p -> TypeHelpers.makeType genArgs p.Type)

            Array.forall2 typeEquals args1 args2
        else
            false

    let areParamTypesEqual strict genArgs args1 args2 =
        areParamTypesEqualWith (typeEquals strict) genArgs args1 args2

// type FSharpEntity with
//     member entity.EnumerateMembersFunctionsAndValues(?includeHierarchy: bool): FSharpMemberOrFunctionOrValue seq =
//         let ownMembers = entity.TryGetMembersFunctionsAndValues()
//         match includeHierarchy with
//         | Some true ->
//             match TypeHelpers.tryGetBaseEntity entity with
//             | Some(baseDef, _) ->
//                 Seq.append ownMembers (baseDef.EnumerateMembersFunctionsAndValues(includeHierarchy=true))
//             | _ -> ownMembers
//         | _ -> ownMembers

//     member entity.TryFindMember(
//         compiledName: string,
//         isInstance: bool,
//         ?argTypes: Fable.Type[],
//         ?genArgs,
//         ?searchHierarchy: bool,
//         ?requireDispatchSlot: bool
//     ) =
//         let doNotRequireDispatchSlot = not(defaultArg requireDispatchSlot false)
//         let genArgs = defaultArg genArgs Map.empty
//         let argTypes =
//             // Remove single unit argument (see note in areParamTypesEqual above)
//             argTypes |> Option.map (function
//                 | [|Fable.Unit|] -> [||]
//                 | argTypes -> argTypes)

//         entity.EnumerateMembersFunctionsAndValues(?includeHierarchy=searchHierarchy)
//         |> Seq.tryFind (fun m2 ->
//             if m2.IsInstanceMember = isInstance
//                 && m2.CompiledName = compiledName
//                 && (doNotRequireDispatchSlot || m2.IsDispatchSlot) then
//                 match argTypes with
//                 | Some argTypes -> areParamTypesEqual genArgs argTypes m2.CurriedParameterGroups
//                 | None -> true
//             else false)

type FsField(fi: FSharpField) =
    let name = FsField.FSharpFieldName fi
    let typ = TypeHelpers.makeType Map.empty fi.FieldType

    interface Fable.Field with
        member _.Name = name
        member _.FieldType = typ
        member _.LiteralValue = fi.LiteralValue
        member _.IsStatic = fi.IsStatic
        member _.IsMutable = fi.IsMutable

        member _.HasDefaultValueAttribute =
            fi.FieldAttributes |> Helpers.hasAttrib Atts.defaultValue

    /// fickl: the field is marked [<Fickl.Core.Curried>]. Fable.AST's Field carries no attributes, so this is read
    /// through the FCS field; a field made by a plugin is never curried.
    member _.IsCurried =
        fi.PropertyAttributes |> Helpers.hasAttrib Atts.ficklCurried
        || fi.FieldAttributes |> Helpers.hasAttrib Atts.ficklCurried

    /// fickl: the field holds a `let` binding of a class, which F# keeps private to the class
    static member IsLetBinding(field: Fable.Field) =
        match field with
        | :? FsField as field ->
            field.FSharpField.IsCompilerGenerated
            && not (field.FSharpField.Name.EndsWith("@", System.StringComparison.Ordinal))
        | _ -> false

    member _.FSharpField: FSharpField = fi

    /// fickl: whether a field keeps its function value curried, see FsField.IsCurried
    static member IsCurriedField(field: Fable.Field) =
        match field with
        | :? FsField as field -> field.IsCurried
        | _ -> false

    /// <summary>Reads the JavaScript symbol key and its declaration file from an FCS-backed field.</summary>
    static member TrySymbolKey(field: Fable.Field) =
        match field with
        | :? FsField as field -> field.SymbolKey
        | _ -> None

    /// <summary>The symbol-key attribute on a field or its record property.</summary>
    member _.SymbolKey =
        Seq.append fi.PropertyAttributes fi.FieldAttributes
        |> Helpers.tryFindAttrib Atts.ficklSymbolKey
        |> Option.map (fun att -> (FsAtt(att) :> Fable.Attribute), fi.DeclarationLocation.FileName)

    static member FSharpFieldName(fi: FSharpField) =
        let rec countConflictingCases acc (ent: FSharpEntity) (name: string) =
            match TypeHelpers.tryGetBaseEntity ent with
            | None -> acc
            | Some(baseClass, _) ->
                let conflicts = baseClass.FSharpFields |> Seq.exists (fun fi -> fi.Name = name)

                let acc =
                    if conflicts then
                        acc + 1
                    else
                        acc

                countConflictingCases acc baseClass name

        let name = fi.Name

        match fi.DeclaringEntity with
        | None -> name
        | Some ent when ent.IsFSharpRecord || ent.IsFSharpUnion -> name
        | Some ent ->
            match countConflictingCases 0 ent name with
            | 0 -> name
            | n -> name + "_" + (string<int> n)

[<RequireQualifiedAccess>]
[<Struct>]
type CompiledValue =
    | Integer of intValue: int
    | Float of floatValue: float
    | Boolean of boolValue: bool

type FsUnionCase(uci: FSharpUnionCase) =
    /// FSharpUnionCase.CompiledName doesn't give the value of CompiledNameAttribute
    /// We must check the attributes explicitly
    static member CompiledName(uci: FSharpUnionCase) =
        uci.Attributes
        |> Helpers.tryFindAttrib Atts.compiledName
        |> Option.map (fun (att: FSharpAttribute) -> att.ConstructorArguments[0] |> snd |> string<obj>)

    static member FullName(uci: FSharpUnionCase) =
        // proper full compiled name (instead of uci.FullName)
        uci.XmlDocSig
        |> Naming.replacePrefix "T:Microsoft.FSharp." "FSharp."
        |> Naming.replacePrefix "T:" ""

    static member CompiledValue(uci: FSharpUnionCase) =
        uci.Attributes
        |> Helpers.tryFindAttrib Atts.compiledValue
        |> Option.bind (fun (att: FSharpAttribute) ->
            match snd att.ConstructorArguments[0] with
            | :? int as value -> Some(CompiledValue.Integer value)
            | :? float as value -> Some(CompiledValue.Float value)
            | :? bool as value -> Some(CompiledValue.Boolean value)
            | :? Enum as value when Enum.GetUnderlyingType(value.GetType()) = typeof<int> ->
                Some(CompiledValue.Integer(box value :?> int))
            | _ -> None
        )

    /// The CaseTest macro: an extra tagged-union test or an erased case's runtime predicate.
    static member CaseTest(uci: FSharpUnionCase) =
        [ Atts.caseTest; Atts.ficklCaseTest ]
        |> List.tryPick (fun fullName -> Helpers.tryFindAttrib fullName uci.Attributes)
        |> Option.map (fun (att: FSharpAttribute) -> att.ConstructorArguments[0] |> snd |> string<obj>)

    /// <summary>Whether the selected CaseTest replaces the erased payload type test; Fable.Core takes precedence.</summary>
    static member CaseTestOverridesTypeTest(uci: FSharpUnionCase) =
        (Helpers.tryFindAttrib Atts.caseTest uci.Attributes).IsNone
        && (Helpers.tryFindAttrib Atts.ficklCaseTest uci.Attributes).IsSome

    interface Fable.UnionCase with
        member _.Name = uci.Name
        member _.FullName = FsUnionCase.FullName uci
        member _.CompiledName = FsUnionCase.CompiledName uci

        member _.UnionCaseFields = uci.Fields |> Seq.mapToList (fun x -> upcast FsField(x))
        member _.Attributes = uci.Attributes |> Seq.map (fun x -> FsAtt(x) :> Fable.Attribute)

type FsAtt(att: FSharpAttribute) =
    interface Fable.Attribute with
        member _.Entity = FsEnt.Ref att.AttributeType
        member _.ConstructorArgs = att.ConstructorArguments |> Seq.mapToList snd

type FsGenParam(p: FSharpGenericParameter) =
    interface Fable.GenericParam with
        member _.Name = TypeHelpers.genParamName p
        member _.IsMeasure = p.IsMeasure
        member _.Constraints = FsGenParam.Constraints p

    static member Constraint(c: FSharpGenericParameterConstraint) =
        if c.IsCoercesToConstraint then
            // It seems sometimes there are circular references so skip the constraints here
            let t = TypeHelpers.makeTypeWithConstraints false Map.empty c.CoercesToTarget
            Fable.Constraint.CoercesTo t |> Some
        elif c.IsMemberConstraint then
            let d = c.MemberConstraintData // TODO: Full member signature hash?
            Fable.Constraint.HasMember(d.MemberName, d.MemberIsStatic) |> Some
        elif c.IsSupportsNullConstraint then
            Some Fable.Constraint.IsNullable
        elif c.IsNotSupportsNullConstraint then
            Some Fable.Constraint.IsNotNullable
        elif c.IsNonNullableValueTypeConstraint then
            Some Fable.Constraint.IsValueType
        elif c.IsReferenceTypeConstraint then
            Some Fable.Constraint.IsReferenceType
        elif c.IsRequiresDefaultConstructorConstraint then
            Some Fable.Constraint.HasDefaultConstructor
        elif c.IsAllowsRefStructConstraint then
            Some Fable.Constraint.HasAllowsRefStruct
        elif c.IsComparisonConstraint then
            Some Fable.Constraint.HasComparison
        elif c.IsEqualityConstraint then
            Some Fable.Constraint.HasEquality
        elif c.IsUnmanagedConstraint then
            Some Fable.Constraint.IsUnmanaged
        elif c.IsDelegateConstraint then
            let d = c.DelegateConstraintData

            let at =
                TypeHelpers.makeTypeWithConstraints false Map.empty d.DelegateTupledArgumentType

            let rt = TypeHelpers.makeTypeWithConstraints false Map.empty d.DelegateReturnType
            Fable.Constraint.IsDelegate(at, rt) |> Some
        elif c.IsEnumConstraint then
            let t = TypeHelpers.makeTypeWithConstraints false Map.empty c.EnumConstraintTarget
            Fable.Constraint.IsEnum t |> Some
        elif c.IsSimpleChoiceConstraint then
            let types =
                c.SimpleChoices
                |> Seq.map (TypeHelpers.makeTypeWithConstraints false Map.empty)
                |> Seq.toList

            Fable.Constraint.SimpleChoice types |> Some
        else
            None // TODO: Document these cases

    static member Constraints(p: FSharpGenericParameter) =
        p.Constraints |> Seq.chooseToList FsGenParam.Constraint

type FsParam(p: FSharpParameter, ?isNamed) =
    let isOptional = p.IsOptionalArg

    let defValue =
        if isOptional then
            p.Attributes
            |> Helpers.tryFindAttrib "System.Runtime.InteropServices.DefaultParameterValueAttribute"
            |> Option.bind (fun att ->
                Seq.tryHead att.ConstructorArguments
                |> Option.map (fun (t, v) ->
                    if isNull v then
                        TypeHelpers.makeType Map.empty t |> makeNullTyped
                    else
                        makeConstFromObj v
                )
            )
        else
            None

    interface Fable.Parameter with
        member _.Name = p.Name
        member _.Type = TypeHelpers.makeType Map.empty p.Type

        member _.Attributes = p.Attributes |> Seq.map (fun x -> FsAtt(x) :> Fable.Attribute)

        member _.IsIn = p.IsInArg
        member _.IsOut = p.IsOutArg
        member _.IsNamed = defaultArg isNamed false
        member _.IsOptional = isOptional
        member _.DefaultValue = defValue

type FsDeclaredType(ent: FSharpEntity, genArgs: IList<FSharpType>) =
    interface Fable.DeclaredType with
        member _.Entity = FsEnt.Ref ent

        member _.GenericArgs = genArgs |> Seq.mapToList (TypeHelpers.makeType Map.empty)

type FsAbstractSignature(s: FSharpAbstractSignature) =
    interface Fable.AbstractSignature with
        member _.Name = s.Name
        member _.DeclaringType = TypeHelpers.makeType Map.empty s.DeclaringType

type FsMemberFunctionOrValue(m: FSharpMemberOrFunctionOrValue) =
    static member CompiledName(m: FSharpMemberOrFunctionOrValue) =
        if FsMemberFunctionOrValue.IsGetter(m) || FsMemberFunctionOrValue.IsSetter(m) then
            Naming.removeGetSetPrefix m.CompiledName
        else
            m.CompiledName

    static member DisplayName(m: FSharpMemberOrFunctionOrValue) =
        if FsMemberFunctionOrValue.IsGetter(m) || FsMemberFunctionOrValue.IsSetter(m) then
            Naming.removeGetSetPrefix m.DisplayNameCore
        else
            m.DisplayNameCore

    // We don't consider indexer properties as getters/setters so they're always compiled as methods
    static member IsGetter(m: FSharpMemberOrFunctionOrValue) =
        m.IsPropertyGetterMethod && Util.countNonCurriedParams m = 0

    static member IsSetter(m: FSharpMemberOrFunctionOrValue) =
        m.IsPropertySetterMethod && Util.countNonCurriedParams m = 1

    /// <summary>Finds a symbol-key attribute on a method or the property whose accessor it implements.</summary>
    static member SymbolKeyAttribute(m: FSharpMemberOrFunctionOrValue) =
        Helpers.tryFindAttrib Atts.ficklSymbolKey m.Attributes
        |> Option.orElseWith (fun () ->
            if m.IsPropertyGetterMethod || m.IsPropertySetterMethod then
                m.DeclaringEntity
                |> Option.bind (fun ent ->
                    ent.MembersFunctionsAndValues
                    |> Seq.tryFind (fun prop -> prop.IsProperty && prop.DisplayName = m.DisplayName)
                    |> Option.bind (fun prop -> Helpers.tryFindAttrib Atts.ficklSymbolKey prop.Attributes)
                )
            else
                None
        )

    /// <summary>Reads native decorators, property/getter presence and conflicting explicit accessor placement.</summary>
    static member JsDecoratorAttributes(m: FSharpMemberOrFunctionOrValue) =
        let decorators (attributes: FSharpAttribute seq) =
            attributes
            |> Seq.filter (fun att -> att.AttributeType.TryFullName = Some Atts.ficklJsDecorator)
            |> Seq.toList

        let property =
            if m.IsPropertyGetterMethod || m.IsPropertySetterMethod then
                m.DeclaringEntity
                |> Option.bind (fun ent ->
                    ent.MembersFunctionsAndValues
                    |> Seq.tryFind (fun prop -> prop.IsProperty && prop.DisplayName = m.DisplayName)
                )
            else
                None

        let propertyAttributes =
            property
            |> Option.map (fun prop -> decorators prop.Attributes)
            |> Option.defaultValue []

        // FCS also exposes property attributes on its generated accessors.
        let ownAttributes =
            decorators m.Attributes
            |> List.filter (fun att ->
                propertyAttributes
                |> List.exists (fun propAtt -> propAtt.Range = att.Range)
                |> not
            )

        let attributes =
            if ownAttributes.IsEmpty then
                propertyAttributes
            else
                ownAttributes

        attributes,
        (not propertyAttributes.IsEmpty),
        (property |> Option.exists (fun prop -> prop.HasGetterMethod)),
        (not propertyAttributes.IsEmpty && not ownAttributes.IsEmpty)

    /// <summary>Whether a member or its property requests a native JavaScript decorator.</summary>
    static member HasJsDecorator(m: FSharpMemberOrFunctionOrValue) =
        let attributes, _, _, _ = FsMemberFunctionOrValue.JsDecoratorAttributes m
        not attributes.IsEmpty

    /// <summary>Finds compiler-generated mutable auto-property storage decorated at the property level.</summary>
    static member JsDecoratedAutoProperty(info: Fable.MemberFunctionOrValue) =
        match info with
        | :? FsMemberFunctionOrValue as info ->
            let m = info.FSharpMemberOrFunctionOrValue
            let _, isProperty, _, _ = FsMemberFunctionOrValue.JsDecoratorAttributes m

            if isProperty && (m.IsPropertyGetterMethod || m.IsPropertySetterMethod) then
                m.DeclaringEntity
                |> Option.bind (fun ent ->
                    ent.MembersFunctionsAndValues
                    |> Seq.tryFind (fun prop ->
                        prop.IsProperty && prop.DisplayName = m.DisplayName && prop.HasSetterMethod
                    )
                    |> Option.bind (fun prop ->
                        ent.FSharpFields
                        |> Seq.tryFind (fun field -> field.IsCompilerGenerated && field.Name = prop.DisplayName + "@")
                        |> Option.map (fun field -> FsField.FSharpFieldName field, prop.DisplayName)
                    )
                )
            else
                None
        | _ -> None

    member _.FSharpMemberOrFunctionOrValue = m

    interface Fable.MemberFunctionOrValue with
        member _.Attributes =
            seq {
                yield! m.Attributes |> Seq.map (fun x -> FsAtt(x) :> Fable.Attribute)

                if not (Helpers.hasAttrib Atts.ficklSymbolKey m.Attributes) then
                    match FsMemberFunctionOrValue.SymbolKeyAttribute m with
                    | Some att -> yield FsAtt(att) :> Fable.Attribute
                    | None -> ()
            }

        member _.CurriedParameterGroups =
            let namedParamsIndex =
                m.Attributes
                |> Helpers.tryFindAttrib Atts.paramObject
                |> Option.map (fun (att: FSharpAttribute) ->
                    match Seq.tryItem 0 att.ConstructorArguments with
                    | Some(_, (:? int as index)) -> index
                    | _ -> 0
                )
                |> Option.orElseWith (fun () ->
                    m.DeclaringEntity
                    |> Option.bind (fun ent -> ent.Attributes |> Helpers.tryFindAttrib Atts.pojoDefinedByConsArgs)
                    |> Option.map (fun _ -> 0)
                )

            let mutable i = -1

            m.CurriedParameterGroups
            |> Seq.mapToList (
                Seq.mapToList (fun p ->
                    i <- i + 1

                    let isNamed =
                        match namedParamsIndex with
                        | Some namedParamsIndex -> i >= namedParamsIndex
                        | None -> false

                    FsParam(p, isNamed = isNamed) :> Fable.Parameter
                )
            )

        member _.HasSpread = Helpers.hasParamArray m
        member _.IsInline = Helpers.isInline m
        member _.IsPublic = Helpers.isNotPrivate m
        member _.IsPrivate = m.Accessibility.IsPrivate
        member _.IsInternal = m.Accessibility.IsInternal
        // Using memb.IsValue doesn't work for function values
        // (e.g. `let ADD = adder()` when adder returns a function)
        member _.IsValue = Helpers.isModuleValueForDeclarations m
        member _.IsDispatchSlot = m.IsDispatchSlot
        member _.IsConstructor = m.IsConstructor
        member _.IsInstance = m.IsInstanceMember
        member _.IsExtension = m.IsExtensionMember
        member _.IsMutable = m.IsMutable
        member _.IsProperty = m.IsProperty
        member _.IsGetter = FsMemberFunctionOrValue.IsGetter(m)
        member _.IsSetter = FsMemberFunctionOrValue.IsSetter(m)

        member _.IsOverrideOrExplicitInterfaceImplementation =
            m.IsOverrideOrExplicitInterfaceImplementation

        member _.DisplayName = FsMemberFunctionOrValue.DisplayName m
        member _.CompiledName = m.CompiledName
        member _.FullName = m.FullName

        member _.GenericParameters =
            m.GenericParameters |> Seq.mapToList (fun p -> FsGenParam(p))

        member _.ReturnParameter = FsParam(m.ReturnParameter) :> Fable.Parameter

        member _.ImplementedAbstractSignatures =
            m.ImplementedAbstractSignatures |> Seq.map (fun s -> FsAbstractSignature(s))

        member _.ApparentEnclosingEntity = m.ApparentEnclosingEntity |> Option.map FsEnt.Ref

        member _.DeclaringEntity = m.DeclaringEntity |> Option.map FsEnt.Ref
        member _.XmlDoc = TypeHelpers.tryGetXmlDoc m.XmlDoc

type FsEnt(maybeAbbrevEnt: FSharpEntity) =
    let ent = Helpers.nonAbbreviatedDefinition maybeAbbrevEnt

    let members = lazy (Helpers.getMembersFunctionsAndValues ent)

    static let tryArrayFullName (ent: FSharpEntity) =
        if ent.IsArrayType then
            let rank =
                match ent.ArrayRank with
                | rank when rank > 1 -> "`" + string<int> rank
                | _ -> ""

            Some("System.Array" + rank)
        else
            None

    member _.FSharpEntity = ent

    static member SourcePath(ent: FSharpEntity) =
        let ent = Helpers.nonAbbreviatedDefinition ent

        ent.DeclarationLocation.FileName |> Path.normalizePathAndEnsureFsExtension

    static member FullName(ent: FSharpEntity) : string =
        let ent = Helpers.nonAbbreviatedDefinition ent

        match tryArrayFullName ent with
        | Some fullName -> fullName
        | None when ent.IsNamespace || ent.IsByRef ->
            match ent.Namespace with
            | Some ns -> ns + "." + ent.CompiledName
            | None -> ent.CompiledName
#if !FABLE_COMPILER
        | None when ent.IsProvided -> ent.LogicalName
#endif
        | None ->
            match ent.TryFullName with
            | Some n -> n
            | None -> ent.LogicalName

    static member Ref(ent: FSharpEntity) : Fable.EntityRef =
        let ent = Helpers.nonAbbreviatedDefinition ent

        let path =
            match ent.Assembly.FileName with
            | Some asmPath ->
                let dllName = Path.GetFileName(asmPath)
                let dllName = dllName.Substring(0, dllName.Length - 4) // Remove .dll extension

                match dllName with
                // When compiling with netcoreapp target, netstandard only contains redirects
                // We can find the actual assembly name from the entity qualified name
                // fickl: QualifiedName is an option since FCS 11; netstandard entities always have one
#if FABLE_COMPILER
                | "netstandard" -> ent.QualifiedName.Split(',').[1].Trim() |> Fable.CoreAssemblyName
#else
                | "netstandard" -> (Option.get ent.QualifiedName).Split(',').[1].Trim() |> Fable.CoreAssemblyName
#endif
                // fickl: the package cache names its further assemblies Fable.Precompiled.<n>, as assemblies loaded
                // together need distinct names
                | dllName when
                    dllName = Naming.fablePrecompile
                    || dllName.StartsWith(Naming.fablePrecompile + ".", StringComparison.Ordinal)
                    ->
                    let sourcePath = FsEnt.SourcePath ent
                    Fable.PrecompiledLib(sourcePath, Path.normalizePath asmPath)
                | dllName when Compiler.CoreAssemblyNames.Contains(dllName) -> Fable.CoreAssemblyName dllName
                | _ -> Path.normalizePath asmPath |> Fable.AssemblyPath
            | None -> FsEnt.SourcePath ent |> Fable.SourcePath

        {
            FullName = FsEnt.FullName ent
            Path = path
        }

    member _.TryFindMember
        (
            compiledName: string,
            isInstance: bool,
            ?argTypes: Fable.Type array,
            ?genArgs,
            // ?searchHierarchy: bool,
            ?requireDispatchSlot: bool,
            ?objParamAcceptsAny: bool
        )
        =
        let objParamAcceptsAny = defaultArg objParamAcceptsAny false
        let doNotRequireDispatchSlot = not (defaultArg requireDispatchSlot false)

        let genArgs = defaultArg genArgs Map.empty

        let argTypes =
            // Remove single unit argument (see note in areParamTypesEqual above)
            argTypes
            |> Option.map (
                function
                | [| Fable.Unit |] -> [||]
                | argTypes -> argTypes
            )

        // entity.EnumerateMembersFunctionsAndValues(?includeHierarchy=searchHierarchy)
        let candidates =
            members.Force()
            |> Seq.filter (fun m ->
                m.CompiledName = compiledName
                && m.IsInstanceMember = isInstance
                && (doNotRequireDispatchSlot || m.IsDispatchSlot)
            )

        match argTypes with
        | None -> Seq.tryHead candidates
        | Some argTypes ->
            let hasParamTypes strict =
                candidates
                |> Seq.tryFind (fun m -> Extensions.areParamTypesEqual strict genArgs argTypes m.CurriedParameterGroups)

            // A loose comparison accepts a generic parameter as equal to any type
            hasParamTypes true
            |> Option.orElseWith (fun () -> hasParamTypes false)
            |> Option.orElseWith (fun () ->
                // Any argument can be passed to an `obj` parameter. F# prefers an overload with a closer parameter
                // type, so this comes last
                if objParamAcceptsAny then
                    let typeEquals argType paramType =
                        match paramType with
                        | Fable.Any -> true
                        | _ -> typeEquals false argType paramType

                    candidates
                    |> Seq.tryFind (fun m ->
                        Extensions.areParamTypesEqualWith typeEquals genArgs argTypes m.CurriedParameterGroups
                    )
                else
                    None
            )

    interface Fable.Entity with
        member _.Ref = FsEnt.Ref ent
        member _.DisplayName = ent.DisplayName
        member _.CompiledName = ent.CompiledName
        member _.FullName = FsEnt.FullName ent

        member _.DeclaringEntity = ent.DeclaringEntity |> Option.map FsEnt.Ref

        member _.BaseType =
            match TypeHelpers.tryGetBaseEntity ent with
            | Some(baseEntity, baseGenArgs) -> Some(upcast FsDeclaredType(baseEntity, baseGenArgs))
            | _ -> None

        member _.Attributes = ent.Attributes |> Seq.map (fun x -> FsAtt(x) :> Fable.Attribute)

        member _.MembersFunctionsAndValues =
            members.Force() |> Seq.map (fun m -> FsMemberFunctionOrValue(m))

        member x.TryFindMember(info: Fable.MemberRefInfo) =
            x.TryFindMember(
                info.CompiledName,
                isInstance = info.IsInstance,
                ?argTypes = (Option.map List.toArray info.NonCurriedArgTypes)
            )
            |> Option.map (fun m -> FsMemberFunctionOrValue(m))

        member _.AllInterfaces =
            ent.AllInterfaces
            |> Seq.choose (fun ifc ->
                if ifc.HasTypeDefinition then
                    Some(upcast FsDeclaredType(ifc.TypeDefinition, ifc.GenericArguments))
                else
                    None
            )

        member _.DeclaredInterfaces =
            ent.DeclaredInterfaces
            |> Seq.choose (fun ifc ->
                if ifc.HasTypeDefinition then
                    Some(upcast FsDeclaredType(ifc.TypeDefinition, ifc.GenericArguments))
                else
                    None
            )

        member _.GenericParameters =
            ent.GenericParameters |> Seq.mapToList (fun p -> FsGenParam(p))

        member _.FSharpFields =
            ent.FSharpFields |> Seq.mapToList (fun x -> FsField(x) :> Fable.Field)

        member _.UnionCases =
            ent.UnionCases |> Seq.mapToList (fun x -> FsUnionCase(x) :> Fable.UnionCase)

        member _.IsPublic =
            not (ent.Accessibility.IsPrivate || Helpers.typeIsHiddenBySignatureFile ent)

        member _.IsPrivate =
            ent.Accessibility.IsPrivate || Helpers.typeIsHiddenBySignatureFile ent

        member _.IsInternal = ent.Accessibility.IsInternal
        member _.IsAbstractClass = ent.IsAbstractClass
        member _.IsNamespace = ent.IsNamespace
        member _.IsFSharpModule = ent.IsFSharpModule
        member _.IsFSharpUnion = ent.IsFSharpUnion
        member _.IsFSharpRecord = ent.IsFSharpRecord
        member _.IsFSharpAbbreviation = maybeAbbrevEnt.IsFSharpAbbreviation
        member _.IsFSharpExceptionDeclaration = ent.IsFSharpExceptionDeclaration
        member _.IsValueType = ent.IsValueType
        member _.IsInterface = ent.IsInterface
        member _.IsMeasure = ent.IsMeasure
        member _.IsByRef = ent.IsByRef
        member _.IsEnum = ent.IsEnum

type Scope = (FSharpMemberOrFunctionOrValue option * Fable.Ident * Fable.Expr option) list

type Context =
    {
        Scope: Scope
        ScopeInlineValues: (FSharpMemberOrFunctionOrValue * FSharpExpr) list
        UsedNamesInRootScope: Set<string>
        UsedNamesInDeclarationScope: HashSet<string>
        CapturedBindings: HashSet<string>
        GenericArgs: Map<string, Fable.Type>
        EnclosingMember: FSharpMemberOrFunctionOrValue option
        PrecompilingInlineFunction: FSharpMemberOrFunctionOrValue option
        CaughtException: Fable.Ident option
        BoundConstructorThis: Fable.Ident option
        BoundMemberThis: Fable.Ident option
        InlinePath: Log.InlinePath list
        CaptureBaseConsCall: (FSharpEntity * (Fable.Expr -> unit)) option
        Witnesses: Fable.Witness list
        // True while translating a quotation body (<@ @>): member calls are kept as-is,
        // not replaced/emitted/inlined, to preserve .NET metadata for QuotationEmitter.
        CapturingQuotation: bool
        /// fickl: false inside the nearest [<Fickl.Core.BoundsChecks(false)>] scope, or a file of a project that sets
        /// FicklBoundsChecks to false, see Util.isBoundsCheckedMember
        BoundsChecked: bool
    }

    static member Create(?usedRootNames) =
        {
            Scope = []
            ScopeInlineValues = []
            UsedNamesInRootScope = defaultArg usedRootNames Set.empty
            UsedNamesInDeclarationScope = Unchecked.defaultof<_>
            CapturedBindings = Unchecked.defaultof<_>
            GenericArgs = Map.empty
            EnclosingMember = None
            PrecompilingInlineFunction = None
            CaughtException = None
            BoundConstructorThis = None
            BoundMemberThis = None
            InlinePath = []
            CaptureBaseConsCall = None
            Witnesses = []
            CapturingQuotation = false
            BoundsChecked = true
        }

type IFableCompiler =
    inherit Compiler
    abstract Transform: Context * FSharpExpr -> Fable.Expr

    abstract ResolveInlineExpr: Context * InlineExpr * Fable.Expr list -> (Fable.Ident * Fable.Expr) list * Fable.Expr

    abstract TryReplace:
        Context *
        SourceLocation option *
        Fable.Type *
        info: Fable.ReplaceCallInfo *
        thisArg: Fable.Expr option *
        args: Fable.Expr list ->
            Fable.Expr option

    abstract WarnOnlyOnce: string * ?range: SourceLocation -> unit

module Helpers =

    let rec nonAbbreviatedDefinition (ent: FSharpEntity) : FSharpEntity =
        if ent.IsFSharpAbbreviation then
            let t = ent.AbbreviatedType

            if t.HasTypeDefinition && t.TypeDefinition <> ent then
                nonAbbreviatedDefinition t.TypeDefinition
            else
                ent
        else
            ent

    // FCS returns the property symbols of an entity in an order that changes between runs
    let getMembersFunctionsAndValues (ent: FSharpEntity) : FSharpMemberOrFunctionOrValue[] =
        let members = ent.TryGetMembersFunctionsAndValues() |> Seq.toArray

        let located =
            members
            |> Array.indexed
            |> Array.choose (fun (i, m) ->
                if m.IsProperty then
                    (m :> FSharpSymbol).DeclarationLocation |> Option.map (fun r -> i, r, m)
                else
                    None
            )

        if located.Length > 1 then
            let sorted =
                located
                |> Array.sortBy (fun (_, r, m) -> r.StartLine, r.StartColumn, m.CompiledName, m.IsInstanceMember)

            located
            |> Array.iteri (fun n (i, _, _) ->
                let _, _, m = sorted[n]
                members[i] <- m
            )

        members

    let rec nonAbbreviatedType (t: FSharpType) : FSharpType =
        let isSameType (t1: FSharpType) (t2: FSharpType) =
            t1.HasTypeDefinition
            && t2.HasTypeDefinition
            && (t1.TypeDefinition = t2.TypeDefinition)

        if t.IsAbbreviation && not (isSameType t t.AbbreviatedType) then
            nonAbbreviatedType t.AbbreviatedType
        elif t.HasTypeDefinition then
            let abbr = t.AbbreviatedType
            // .IsAbbreviation doesn't eval to true for generic numbers
            // See https://github.com/Microsoft/visualfsharp/issues/5992
            if t.GenericArguments.Count = abbr.GenericArguments.Count then
                t
            else
                abbr
        else
            t

    let getGenericArguments (t: FSharpType) =
        // Accessing .GenericArguments for a generic parameter will fail
        if t.IsGenericParameter then
            [||] :> IList<_>
        else
            (nonAbbreviatedType t).GenericArguments

    type TrimRootModule =
        | TrimRootModule of Compiler
        | NoTrimRootModule

    let private getEntityMangledName trimRootModule (ent: Fable.EntityRef) =
        let fullName = ent.FullName

        match trimRootModule, ent.Path with
        | TrimRootModule com, (Fable.SourcePath sourcePath | Fable.PrecompiledLib(sourcePath, _)) ->
            let rootMod, _ = com.GetRootModule(sourcePath)

            if fullName.StartsWith(rootMod, StringComparison.Ordinal) then
                fullName.Substring(rootMod.Length).TrimStart('.')
            else
                fullName
        // Ignore entities for which we don't have implementation file data
        | TrimRootModule _, (Fable.AssemblyPath _ | Fable.CoreAssemblyName _)
        | NoTrimRootModule, _ -> fullName

    let cleanNameAsJsIdentifier (name: string) =
        if name = ".ctor" then
            "$ctor"
        else
            name.Replace('.', '_').Replace('`', '$')

    let cleanNameAsRustIdentifier (name: string) =
        let name =
            if name.Length > 0 && Char.IsDigit(name, 0) then
                "_" + name
            else
                name

        if name |> String.exists (fun c -> not (c = '_' || Char.IsLetterOrDigit(c))) then
            name |> String.collect Naming.replaceCharRust
        else
            name

    let memberNameAsRustIdentifier (name: string) part =
        let f = cleanNameAsRustIdentifier

        let join sep s o =
            (f s)
            + (if String.IsNullOrEmpty(o) then
                   ""
               else
                   sep + o)

        match part with
        | Naming.InstanceMemberPart(s, o) -> join "_" s o, Naming.NoMemberPart
        | Naming.StaticMemberPart(s, o) -> join "__" s o, Naming.NoMemberPart
        | Naming.NoMemberPart -> f name, part.Replace(f)

    let getEntityDeclarationName (com: Compiler) (entRef: Fable.EntityRef) =
        let entityName = getEntityMangledName (TrimRootModule com) entRef

        let name, part = (entityName |> cleanNameAsJsIdentifier, Naming.NoMemberPart)

        let sanitizedName =
            match com.Options.Language with
            | Python ->
                // Python classes are declared with PascalCase names (PEP 8), so entity
                // references must use the same casing as the declaration
                let name = Fable.Py.Naming.toPascalCase name
                Fable.Py.Naming.sanitizeIdent Fable.Py.Naming.pyBuiltins.Contains name part
            | Rust -> (entityName |> cleanNameAsRustIdentifier)
            | Dart -> Naming.sanitizeDartIdent (fun _ -> false) name part
            | _ -> Naming.sanitizeJsIdent (fun _ -> false) name part

        sanitizedName

    /// fickl: whether `[<NoOverloadSuffix>]` is on the member, or on the property it accesses
    let hasNoOverloadSuffixOnMember (memb: FSharpMemberOrFunctionOrValue) =
        let has (atts: FSharpAttribute seq) =
            atts
            |> Seq.exists (fun att -> att.AttributeType.TryFullName = Some Atts.ficklNoOverloadSuffix)

        has memb.Attributes
        || (memb.IsPropertyGetterMethod || memb.IsPropertySetterMethod)
           && memb.DeclaringEntity
              |> Option.exists (fun ent ->
                  ent.MembersFunctionsAndValues
                  |> Seq.exists (fun prop ->
                      prop.IsProperty && prop.DisplayName = memb.DisplayName && has prop.Attributes
                  )
              )

    /// fickl: the methods of the entity that share the member's compiled name, the member included. Properties are
    /// left out: FCS lists a property beside its accessors.
    let getOverloads (ent: FSharpEntity) (memb: FSharpMemberOrFunctionOrValue) =
        ent.MembersFunctionsAndValues
        |> Seq.filter (fun m ->
            not m.IsProperty
            && m.CompiledName = memb.CompiledName
            && m.IsInstanceMember = memb.IsInstanceMember
        )
        |> Seq.length

    /// fickl: `[<NoOverloadSuffix>]` on a member drops its overload hash; on a type, it drops the hash of each
    /// member that is not overloaded
    let hasNoOverloadSuffix (ent: FSharpEntity) (memb: FSharpMemberOrFunctionOrValue) =
        hasNoOverloadSuffixOnMember memb
        || ent.Attributes
           |> Seq.exists (fun att -> att.AttributeType.TryFullName = Some Atts.ficklNoOverloadSuffix)
           && getOverloads ent memb <= 1

    let getOverloadSuffixFrom (ent: FSharpEntity) (memb: FSharpMemberOrFunctionOrValue) =
        match ent.CompiledName with
        // HACK for compiling FSharpMap/FSharpSet in fable-library
        | "FSharpMap"
        | "FSharpSet" -> ""
        | _ when hasNoOverloadSuffix ent memb -> ""
        | _ ->
            let entGenParams = ent.GenericParameters |> Seq.mapToList TypeHelpers.genParamName

            let paramTypeGroupsOf (memb: FSharpMemberOrFunctionOrValue) =
                memb.CurriedParameterGroups
                |> Seq.mapToList (Seq.mapToList (fun p -> TypeHelpers.makeType Map.empty p.Type))

            let paramTypeGroups = paramTypeGroupsOf memb

            // op_Implicit/op_Explicit can be overloaded by return type, so include it in the hash
            match memb.CompiledName with
            | "op_Implicit"
            | "op_Explicit" ->
                let returnType = TypeHelpers.makeType Map.empty memb.ReturnParameter.Type
                OverloadSuffix.getHashWithReturnType entGenParams paramTypeGroups returnType
            // A type the compiler sees only as an assembly, such as System.Lazy, is replaced by a runtime library type
            // with overloads of its own, so the hash cannot depend on which overloads the assembly has
            | _ when Option.isNone (FsEnt.Ref ent).SourcePath -> OverloadSuffix.getHash entGenParams paramTypeGroups
            | _ ->
                let overloads =
                    ent.MembersFunctionsAndValues
                    |> Seq.filter (fun m ->
                        not m.IsProperty
                        && m.CompiledName = memb.CompiledName
                        && m.IsInstanceMember = memb.IsInstanceMember
                    )
                    |> Seq.map paramTypeGroupsOf

                OverloadSuffix.getHashAmongOverloads entGenParams overloads paramTypeGroups

    let private getMemberMangledName trimRootModule (memb: FSharpMemberOrFunctionOrValue) =
        if memb.IsExtensionMember then
            let overloadSuffix =
                if hasNoOverloadSuffixOnMember memb then
                    ""
                else
                    memb.CurriedParameterGroups
                    |> Seq.mapToList (Seq.mapToList (fun p -> TypeHelpers.makeType Map.empty p.Type))
                    |> OverloadSuffix.getExtensionHash

            let entName =
                memb.ApparentEnclosingEntity
                |> Option.map FsEnt.Ref
                |> Option.map (getEntityMangledName NoTrimRootModule)
                |> Option.defaultValue ""

            entName, Naming.InstanceMemberPart(memb.CompiledName, overloadSuffix)
        else
            match memb.DeclaringEntity with
            | Some ent ->
                let entRef = FsEnt.Ref ent
                let entName = getEntityMangledName trimRootModule entRef

                if ent.IsFSharpModule then
                    match trimRootModule, entName with
                    | TrimRootModule com, _ when com.Options.Language = Rust -> memb.CompiledName, Naming.NoMemberPart // module prefix for Rust
                    | _, s when System.String.IsNullOrEmpty(s) -> memb.CompiledName, Naming.NoMemberPart
                    | _, moduleName -> moduleName, Naming.StaticMemberPart(memb.CompiledName, "")
                else
                    let overloadSuffix = getOverloadSuffixFrom ent memb

                    if memb.IsInstanceMember then
                        entName, Naming.InstanceMemberPart(memb.CompiledName, overloadSuffix)
                    else
                        // Special case of non-mangled static classes to easily expose methods with optional args, etc, to native code
                        // TODO: If entity is not mangled and Erase attribute is not present, raise warning
                        match Util.tryMangleAttribute ent.Attributes with
                        | Some false -> memb.CompiledName, Naming.NoMemberPart
                        | Some true
                        | None -> entName, Naming.StaticMemberPart(memb.CompiledName, overloadSuffix)
            | None -> memb.CompiledName, Naming.NoMemberPart

    /// Returns the sanitized name for the member declaration and whether it has an overload suffix
    let getMemberDeclarationName (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        let name, part = getMemberMangledName (TrimRootModule com) memb

        let name, part =
            match com.Options.Language, memb.DeclaringEntity with
            | Rust, Some ent when memb.IsExtensionMember ->
                // For Rust, add entity prefix to extension methods
                cleanNameAsRustIdentifier name, part.Replace(cleanNameAsRustIdentifier)
            | Rust, Some ent when ent.IsInterface && not memb.IsDispatchSlot ->
                // For Rust, add entity prefix to default static interface members
                cleanNameAsRustIdentifier name, part.Replace(cleanNameAsRustIdentifier)
            | Rust, _ ->
                // for Rust, no entity prefix for other members
                memberNameAsRustIdentifier name part
            | _ -> cleanNameAsJsIdentifier name, part.Replace(cleanNameAsJsIdentifier)

        let sanitizedName =
            match com.Options.Language with
            | Python ->
                let name =
                    // Don't snake_case the prefix for [<CompiledName>] members. This is
                    // largely subsumed by the re-casing of the whole composed name below,
                    // but keeps the intent explicit at this step.
                    match memb.Attributes |> Helpers.tryFindAttrib Atts.compiledName with
                    | Some _ -> name
                    | _ -> Fable.Py.Naming.toPythonNaming name

                // Import/reference sites re-case the full composed name unconditionally
                // (see the imports printer in Fable2Python.Transforms), so re-case it here
                // too to keep declarations and references in agreement. This is what makes
                // a lowercase member with an overload suffix, e.g. `foo__ctor_Z<hash>`, be
                // both declared and imported as `foo__ctor_z<hash>`.
                //
                // Caveat: being unconditional, this also overrides the [<CompiledName>] skip
                // above when the composed name has no uppercase entity/module prefix, i.e. a
                // root-level compiled name starting lowercase is snake_cased. Prefixed names
                // (class / nested-module members) keep their uppercase prefix, so toPythonNaming
                // is a no-op there and the compiled name survives.
                Fable.Py.Naming.sanitizeIdent Fable.Py.Naming.pyBuiltins.Contains name part
                |> Fable.Py.Naming.toPythonNaming
            | Rust -> Naming.buildNameWithoutSanitation name part
            | Dart -> Naming.sanitizeDartIdent (fun _ -> false) name part
            | Beam when memb.IsProperty || memb.IsPropertyGetterMethod || memb.IsPropertySetterMethod ->
                // decision: BEAM accessors carry a kind marker because snake_case merges `set_Foo` with `SetFoo` (and `get_Foo` with `GetFoo`).
                // invariant: A CLI event's property symbol and its getter method receive the same marker.
                // invariant: Declarations and local, cross-file, and referenced-library calls derive the accessor marker from the same member metadata.
                Naming.sanitizeJsIdent (fun _ -> false) name part + Naming.beamAccessorSuffix
            | _ -> Naming.sanitizeJsIdent (fun _ -> false) name part

        let hasOverloadSuffix = not (String.IsNullOrEmpty(part.OverloadSuffix))
        sanitizedName, hasOverloadSuffix

    /// Used to identify members uniquely in the inline expressions dictionary
    let getMemberUniqueName (memb: FSharpMemberOrFunctionOrValue) : string =
        getMemberMangledName NoTrimRootModule memb ||> Naming.buildNameWithoutSanitation

    let getMemberDisplayName (memb: FSharpMemberOrFunctionOrValue) =
        FsMemberFunctionOrValue.DisplayName memb

    let isUsedName (ctx: Context) name =
        ctx.UsedNamesInRootScope.Contains name
        || ctx.UsedNamesInDeclarationScope.Contains name

    let getIdentUniqueName (com: Compiler) (ctx: Context) name =
        // Reserve the emitted Python name so tuple-match temporaries cannot shadow
        // existing bindings when camelCase is converted to snake_case.
        let name =
            match com.Options.Language with
            | Python -> Fable.Py.Naming.toPythonNaming name
            | _ -> name

        let sanitizeIdent =
            match com.Options.Language with
            | Python -> Fable.Py.Naming.sanitizeIdent
            | Dart -> Naming.sanitizeDartIdent
            | Rust -> Naming.sanitizeRustIdent
            | _ -> Naming.sanitizeJsIdent

        let name = (name, Naming.NoMemberPart) ||> sanitizeIdent (isUsedName ctx)

        ctx.UsedNamesInDeclarationScope.Add(name) |> ignore
        name

    let isUnit (typ: FSharpType) =
        let typ = nonAbbreviatedType typ

        if typ.HasTypeDefinition then
            typ.TypeDefinition.TryFullName = Some Types.unit
        else
            false

    let isByRefType (typ: FSharpType) =
        typ.HasTypeDefinition && typ.TypeDefinition.IsByRef
    // && ( typ.TypeDefinition.DisplayName = "byref" ||
    //      typ.TypeDefinition.DisplayName = "inref" ||
    //      typ.TypeDefinition.DisplayName = "outref")

    let isInRefType (typ: FSharpType) =
        typ.HasTypeDefinition && typ.TypeDefinition.DisplayName = "inref"

    let isByRefValue (value: FSharpMemberOrFunctionOrValue) =
        // Value type "this" is passed as inref, so it has to be excluded
        // (Note: the non-abbreviated type of inref and outref is byref)
        value.IsValue && not value.IsMemberThisValue && isByRefType value.FullType

    let tryFindAttrib fullName (attributes: FSharpAttribute seq) =
        attributes
        |> Seq.tryPick (fun att ->
            match (nonAbbreviatedDefinition att.AttributeType).TryFullName with
            | Some fullName2 ->
                if fullName = fullName2 then
                    Some att
                else
                    None
            | None -> None
        )

    let hasAttrib attFullName (attributes: FSharpAttribute seq) =
        attributes
        |> Seq.exists (fun att ->
            match (nonAbbreviatedDefinition att.AttributeType).TryFullName with
            | Some attFullName2 -> attFullName = attFullName2
            | None -> false
        )

    // When compiling to TypeScript, we want to captuer classes that use the
    // [<Global>] attribute on the type and[<ParamObject>] on the constructors
    // so we can transform it into an interface

    let tryPickAttrib attFullNames (attributes: FSharpAttribute seq) =
        let attFullNames = Map attFullNames

        attributes
        |> Seq.tryPick (fun att ->
            match (nonAbbreviatedDefinition att.AttributeType).TryFullName with
            | Some fullName -> Map.tryFind fullName attFullNames
            | None -> None
        )

    let tryAttribConsArg (att: FSharpAttribute) index (defValue: 'T) (f: obj -> 'T option) =
        let consArgs = att.ConstructorArguments

        if consArgs.Count <= index then
            defValue
        else
            consArgs[index] |> snd |> f |> Option.defaultValue defValue

    let tryBoolean: obj -> bool option =
        function
        | (:? bool as x) -> Some x
        | _ -> None

    let tryString: obj -> string option =
        function
        | (:? string as x) -> Some x
        | _ -> None

    let tryDefinition (typ: FSharpType) =
        let typ = nonAbbreviatedType typ

        if typ.HasTypeDefinition then
            let tdef = typ.TypeDefinition
            Some(tdef, tdef.TryFullName)
        else
            None

    let getFsTypeFullName (typ: FSharpType) =
        match tryDefinition typ with
        | Some(_, Some fullName) -> fullName
        | _ -> Naming.unknown

    let isInline (memb: FSharpMemberOrFunctionOrValue) =
        match memb.InlineAnnotation with
        | FSharpInlineAnnotation.NeverInline
        | FSharpInlineAnnotation.OptionalInline -> false
        | FSharpInlineAnnotation.AlwaysInline
        | FSharpInlineAnnotation.AggressiveInline -> true

    let hasOwnSignatureFile (ent: FSharpEntity) =
        not ent.IsNamespace
        && (
            match ent.SignatureLocation with
            | None -> false
            | Some m -> m.FileName.EndsWith(".fsi", StringComparison.Ordinal)
        )

    let parentHasSignatureFile (declaringEntity: FSharpEntity option) =
        declaringEntity
        |> Option.map (fun ent -> hasOwnSignatureFile ent)
        |> Option.defaultValue false

    let topLevelBindingHiddenBySignatureFile (v: FSharpMemberOrFunctionOrValue) =
        v.IsModuleValueOrMember
        && not v.HasSignatureFile
        && parentHasSignatureFile v.DeclaringEntity

    let typeIsHiddenBySignatureFile (ent: FSharpEntity) =
        not (hasOwnSignatureFile ent) && parentHasSignatureFile ent.DeclaringEntity

    let isNotPrivate (memb: FSharpMemberOrFunctionOrValue) =
        if memb.IsCompilerGenerated then
            false
        elif topLevelBindingHiddenBySignatureFile memb then
            false
        else
            not memb.Accessibility.IsPrivate

    let isPublic (memb: FSharpMemberOrFunctionOrValue) =
        if memb.IsCompilerGenerated then
            false
        else
            memb.Accessibility.IsPublic

    let makeRange (r: Range) =
        SourceLocation.Create(
            start =
                {
                    line = r.StartLine
                    column = r.StartColumn
                },
            ``end`` =
                {
                    line = r.EndLine
                    column = r.EndColumn
                },
            file = r.FileName
        )

    let makeRangeFrom (fsExpr: FSharpExpr) = Some(makeRange fsExpr.Range)

    let unionCaseTag (com: IFableCompiler) (ent: FSharpEntity) (unionCase: FSharpUnionCase) =
        try
            // If the order of cases changes in the declaration, the tag has to change too.
            // Mark all files using the case tag as watch dependencies.
            com.AddWatchDependency(FsEnt.SourcePath ent)

            ent.UnionCases |> Seq.findIndex (fun uci -> unionCase.Name = uci.Name)
        with _ ->
            failwith $"Cannot find case %s{unionCase.Name} in %s{FsEnt.FullName ent}"

    /// Apply case rules to case name if there's no explicit compiled name or compiled value
    let transformStringEnum (rule: CaseRules) (unionCase: FSharpUnionCase) =
        match FsUnionCase.CompiledName unionCase, FsUnionCase.CompiledValue unionCase with
        | Some name, _ -> name |> makeStrConst
        | _, Some(CompiledValue.Boolean value) -> makeBoolConst value
        | _, Some(CompiledValue.Float value) -> makeFloatConst value
        | _, Some(CompiledValue.Integer value) -> makeIntConst value
        | _ ->
            match unionCase.Attributes |> tryFindAttrib Atts.emitAttr with
            | Some att ->
                let macro = tryAttribConsArg att 0 "" tryString

                let emitInfo: Fable.EmitInfo =
                    {
                        Macro = macro
                        IsStatement = false
                        CallInfo = Fable.CallInfo.Create()
                    }

                Fable.Emit(emitInfo, Fable.Any, None)
            | None -> Naming.applyCaseRule rule unionCase.Name |> makeStrConst

    // let isModuleMember (memb: FSharpMemberOrFunctionOrValue) =
    //     match memb.DeclaringEntity with
    //     | Some ent -> ent.IsFSharpModule
    //     | None -> true // Compiler-generated members

    /// Using memb.IsValue doesn't work for function values
    /// (e.g. `let ADD = adder()` when adder returns a function)
    let isModuleValueForDeclarations (memb: FSharpMemberOrFunctionOrValue) =
        memb.CurriedParameterGroups.Count = 0 && memb.GenericParameters.Count = 0

    // Mutable public values must be called as functions in JS (see #986)
    let isModuleValueCompiledAsFunction (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        match com.Options.Language with
        | Python
        | JavaScript
        | TypeScript -> memb.IsMutable && isNotPrivate memb
        | Rust -> true // always
        | Php
        | Dart
        | Beam -> false

    let isModuleValueForCalls com (declaringEntity: FSharpEntity) (memb: FSharpMemberOrFunctionOrValue) =
        declaringEntity.IsFSharpModule
        && isModuleValueForDeclarations memb
        && not (isModuleValueCompiledAsFunction com memb)

    let rec getAllInterfaceMembers (ent: FSharpEntity) =
        seq {
            yield! getMembersFunctionsAndValues ent

            for parent in ent.DeclaredInterfaces do
                match tryDefinition parent with
                | Some(e, _) -> yield! getAllInterfaceMembers e
                | None -> ()
        }

    /// Test if the name corresponds to this interface or anyone in its hierarchy
    let rec testInterfaceHierarchy interfaceFullName interfaceType =
        match tryDefinition interfaceType with
        | Some(e, Some fullName) ->
            if interfaceFullName = fullName then
                true
            else
                e.DeclaredInterfaces |> Seq.exists (testInterfaceHierarchy interfaceFullName)
        | _ -> false

    let hasParamArray (memb: FSharpMemberOrFunctionOrValue) =

        let hasParamArray (memb: FSharpMemberOrFunctionOrValue) =
            if memb.CurriedParameterGroups.Count <> 1 then
                false
            else
                let args = memb.CurriedParameterGroups[0]
                args.Count > 0 && args[args.Count - 1].IsParamArrayArg

        let hasParamSeq (memb: FSharpMemberOrFunctionOrValue) =
            Seq.tryLast memb.CurriedParameterGroups
            |> Option.bind Seq.tryLast
            |> Option.map (fun lastParam -> hasAttrib Atts.paramList lastParam.Attributes)
            |> Option.defaultValue false

        hasParamArray memb || hasParamSeq memb

    type UnionPattern =
        | OptionUnion of typ: FSharpType * isStruct: bool
        | ListUnion of FSharpType
        | ErasedUnion of tdef: FSharpEntity * genArgs: IList<FSharpType> * rule: CaseRules
        | ErasedUnionCase
        | TypeScriptTaggedUnion of tdef: FSharpEntity * genArgs: IList<FSharpType> * tagName: string * rule: CaseRules
        | StringEnum of tdef: FSharpEntity * rule: CaseRules
        | DiscriminatedUnion of tdef: FSharpEntity * genArgs: IList<FSharpType>

    let getUnionPattern (typ: FSharpType) (unionCase: FSharpUnionCase) : UnionPattern =
        let typ = nonAbbreviatedType typ

        let getCaseRule (att: FSharpAttribute) =
            match Seq.tryHead att.ConstructorArguments with
            | Some(_, (:? int as rule)) -> enum<CaseRules>(rule)
            | _ -> CaseRules.LowerFirst

        unionCase.Attributes
        |> Seq.tryPick (fun att ->
            match att.AttributeType.TryFullName with
            | Some Atts.erase -> Some ErasedUnionCase
            | _ -> None
        )
        |> Option.defaultWith (fun () ->
            match tryDefinition typ with
            | None -> failwith "Union without definition"
            | Some(tdef, fullName) ->
                match defaultArg fullName tdef.CompiledName with
                | Types.valueOption -> OptionUnion(typ.GenericArguments[0], true)
                | Types.option -> OptionUnion(typ.GenericArguments[0], false)
                | Types.list -> ListUnion typ.GenericArguments[0]
                | _ ->
                    tdef.Attributes
                    |> Seq.tryPick (fun att ->
                        match att.AttributeType.TryFullName with
                        | Some Atts.erase -> Some(ErasedUnion(tdef, typ.GenericArguments, getCaseRule att))
                        | Some Atts.stringEnum -> Some(StringEnum(tdef, getCaseRule att))
                        | Some Atts.tsTaggedUnion ->
                            match Seq.tryItem 0 att.ConstructorArguments, Seq.tryItem 1 att.ConstructorArguments with
                            | Some(_, (:? string as name)), None ->
                                Some(TypeScriptTaggedUnion(tdef, typ.GenericArguments, name, CaseRules.LowerFirst))
                            | Some(_, (:? string as name)), Some(_, (:? int as rule)) ->
                                Some(TypeScriptTaggedUnion(tdef, typ.GenericArguments, name, enum<CaseRules>(rule)))
                            | _ -> failwith "Invalid TypeScriptTaggedUnion attribute"
                        | _ -> None
                    )
                    |> Option.defaultValue (DiscriminatedUnion(tdef, typ.GenericArguments))
        )

    let tryGetFieldTag (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        if com.Options.Language = Dart && hasAttrib Atts.dartIsConst memb.Attributes then
            Some "const"
        else
            None

module Patterns =
    open FSharpExprPatterns
    open Helpers

    let inline (|Rev|) x = List.rev x
    let inline (|AsArray|) x = Array.ofSeq x
    let inline (|LazyValue|) (x: Lazy<'T>) = x.Value
    let inline (|Transform|) (com: IFableCompiler) ctx e = com.Transform(ctx, e)
    let inline (|FieldName|) (fi: FSharpField) = fi.Name

    [<return: Struct>]
    let (|CommonNamespace|_|) =
        function
        | (FSharpImplementationFileDeclaration.Entity(ent, subDecls)) :: restDecls when ent.IsNamespace ->
            let commonName = ent.CompiledName

            (Some subDecls, restDecls)
            ||> List.fold (fun acc decl ->
                match acc, decl with
                | (Some subDecls), (FSharpImplementationFileDeclaration.Entity(ent, subDecls2)) ->
                    if ent.CompiledName = commonName then
                        Some(subDecls @ subDecls2)
                    else
                        None
                | _ -> None
            )
            |> Option.map (fun subDecls -> ent, subDecls)
            |> ValueOption.ofOption
        | _ -> ValueNone

    let inline (|NonAbbreviatedType|) (t: FSharpType) = nonAbbreviatedType t

    let (|IgnoreAddressOf|) (expr: FSharpExpr) =
        match expr with
        | AddressOf value -> value
        | _ -> expr

    [<return: Struct>]
    let (|TypeDefinition|_|) (NonAbbreviatedType t) =
        if t.HasTypeDefinition then
            ValueSome t.TypeDefinition
        else
            ValueNone

    /// DOES NOT check if the type is abbreviated, mainly intended to identify Fable.Core.Applicable
    [<return: Struct>]
    let (|FSharpExprTypeFullName|_|) (e: FSharpExpr) =
        let t = e.Type

        if t.HasTypeDefinition then
            match t.TypeDefinition.TryFullName with
            | Some n -> ValueSome n
            | None -> ValueNone
        else
            ValueNone

    let (|MemberFullName|) (memb: FSharpMemberOrFunctionOrValue) = memb.FullName

    [<return: Struct>]
    let (|UnionCaseTesterFor|_|) (memb: FSharpMemberOrFunctionOrValue) =
        match memb.DeclaringEntity with
        | Some ent when ent.IsFSharpUnion ->
            // if memb.IsUnionCaseTester then // insufficient, could be an interface member
            if
                memb.IsPropertyGetterMethod
                && not memb.IsDispatchSlot
                && not memb.IsOverrideOrExplicitInterfaceImplementation
                && memb.LogicalName.StartsWith("get_Is", StringComparison.Ordinal)
            then
                let unionCaseName = memb.LogicalName |> Naming.replacePrefix "get_Is" ""

                match ent.UnionCases |> Seq.tryFind (fun uc -> uc.Name = unionCaseName) with
                | Some uc -> ValueSome uc
                | None -> ValueNone
            else
                ValueNone
        | _ -> ValueNone

    [<return: Struct>]
    let (|RefType|_|) =
        function
        | TypeDefinition tdef as t when tdef.TryFullName = Some Types.refCell -> ValueSome t
        | _ -> ValueNone

    /// Detects AST pattern of "raise MatchFailureException()"
    [<return: Struct>]
    let (|RaisingMatchFailureExpr|_|) (expr: FSharpExpr) =
        match expr with
        | Call(None, methodInfo, [], [ _unitType ], [ value ]) ->
            match methodInfo.FullName with
            | "Microsoft.FSharp.Core.Operators.raise" ->
                match value with
                | NewRecord(recordType, [ Const(value, _valueT); _rangeFrom; _rangeTo ]) ->
                    match recordType.TypeDefinition.TryFullName with
                    | Some Types.matchFail -> ValueSome(value.ToString())
                    | _ -> ValueNone
                | _ -> ValueNone
            | _ -> ValueNone
        | _ -> ValueNone

    [<return: Struct>]
    let (|NestedLambda|_|) x =
        let rec nestedLambda args =
            function
            | Lambda(arg, body) -> nestedLambda (arg :: args) body
            | body -> List.rev args, body

        match x with
        | Lambda(arg, body) -> nestedLambda [ arg ] body |> ValueSome
        | _ -> ValueNone

    [<return: Struct>]
    let (|ForOf|_|) =
        function
        | Let((_, value, _), // Coercion to seq
              Let((_, Call(None, meth, _, [], []), _), TryFinally(WhileLoop(_, Let((ident, _, _), body), _), _, _, _)))
        | Let((_, Call(Some value, meth, _, [], []), _), TryFinally(WhileLoop(_, Let((ident, _, _), body), _), _, _, _)) when
            // Using only the compiled name is riskier but with the fullName we miss some cases
            // TODO: Check the return type of meth is or implements IEnumerator
            meth.CompiledName = "GetEnumerator"
            ->
            // when meth.FullName = "System.Collections.Generic.IEnumerable.GetEnumerator" ->
            ValueSome(ident, value, body)
        // optimized "for x in list"
        | Let((_, UnionCaseGet(value, typ, unionCase, field), _), WhileLoop(_, Let((ident, _, _), body), _)) when
            (getFsTypeFullName typ) = Types.list
            && unionCase.Name = "op_ColonColon"
            && field.Name = "Tail"
            ->
            ValueSome(ident, value, body)
        // optimized "for _x in list"
        | Let((ident, UnionCaseGet(value, typ, unionCase, field), _), WhileLoop(_, body, _)) when
            (getFsTypeFullName typ) = Types.list
            && unionCase.Name = "op_ColonColon"
            && field.Name = "Tail"
            ->
            ValueSome(ident, value, body)
        | _ -> ValueNone

    /// Matches an `int` range operator with a compile-time-constant, non-zero step,
    /// e.g. `start .. -1 .. stop` or `start .. 2 .. stop`. Any coercion to `seq` is stripped.
    /// A zero step is left to the range function, which throws for it.
    [<return: Struct>]
    let (|ConstStepIntRange|_|) (expr: FSharpExpr) =
        let rec stripCoerce =
            function
            | Coerce(_, inner) -> stripCoerce inner
            | e -> e

        match stripCoerce expr with
        | Call(None, meth, _, _, [ start; Const((:? int as step), _); stop ]) when
            meth.CompiledName = "op_RangeStep" && step <> 0
            ->
            ValueSome(start, step, stop)
        | _ -> ValueNone

    /// A `for x in start .. step .. stop do` loop with a constant int step, which F# does
    /// not lower to a fast counted loop (unlike `to`/`downto`) and would otherwise allocate
    /// a range sequence + enumerator. Yields the loop variable, bounds, step and body.
    ///
    /// F# desugars `for i in <range> do` to `let inputSequence = <range> in <for-of>`,
    /// so the range is bound one level above the enumerator loop matched by `ForOf`.
    [<return: Struct>]
    let (|ForOfConstStepRange|_|) =
        function
        | Let((seqVar, ConstStepIntRange(start, step, stop), _), ForOf(ident, Value enumeratedVar, body)) when
            seqVar.Equals(enumeratedVar)
            ->
            ValueSome(ident, start, step, stop, body)
        | _ -> ValueNone

    [<return: Struct>]
    let (|MutableArrayValue|_|) (expr: FSharpExpr) =
        let isMutableArray (v: FSharpMemberOrFunctionOrValue) =
            v.IsMutable
            && v.FullType.HasTypeDefinition
            && v.FullType.TypeDefinition.IsArrayType

        match expr with
        | Value v when isMutableArray v -> ValueSome v
        | Call(None, v, _, _, []) when isMutableArray v -> ValueSome v
        | _ -> ValueNone

    [<return: Struct>]
    let (|MutableArrayLengthMinusOne|_|) (expr: FSharpExpr) =
        let isDeclaredIn entityFullName (memb: FSharpMemberOrFunctionOrValue) =
            memb.DeclaringEntity
            |> Option.bind (fun ent -> ent.TryFullName)
            |> Option.exists ((=) entityFullName)

        match expr with
        | Call(None, minus, _, _, [ length; Const((:? int as one), _) ]) when
            minus.CompiledName = "op_Subtraction" && one = 1
            ->
            match length with
            | Call(None, memb, _, _, [ MutableArrayValue arr as arrExpr ]) when
                memb.CompiledName = "Length"
                && isDeclaredIn "Microsoft.FSharp.Collections.ArrayModule" memb
                ->
                ValueSome(arr, arrExpr, false)
            | Call(Some(MutableArrayValue arr as arrExpr), memb, _, _, []) when
                memb.CompiledName = "get_Length" && isDeclaredIn "System.Array" memb
                ->
                ValueSome(arr, arrExpr, true)
            | _ -> ValueNone
        | _ -> ValueNone

    [<return: Struct>]
    let (|ForInMutableArray|_|) =
        function
        | FastIntegerForLoop(Const _ as start,
                             (MutableArrayLengthMinusOne(arr, arrExpr, false) as limit),
                             Lambda(idx,
                                    Let((elemVar,
                                         (Call(None, getArray, _, _, [ MutableArrayValue arr'; Value idx' ]) as elemExpr),
                                         _),
                                        rest)),
                             true,
                             _,
                             _) when
            idx.IsCompilerGenerated
            && getArray.CompiledName = "GetArray"
            && arr.Equals(arr')
            && idx.Equals(idx')
            ->
            ValueSome(start, limit, arrExpr, idx, elemVar, elemExpr, rest)
        | _ -> ValueNone

    /// This matches the boilerplate generated for TryGetValue/TryParse/DivRem (see #154, or #1744)
    /// where the F# compiler automatically passes a byref arg and returns it as a tuple
    [<return: Struct>]
    let (|ByrefArgToTuple|_|) =
        function
        | Let((outArg1, (DefaultValue _ as def), _),
              NewTuple(_, [ Call(callee, memb, ownerGenArgs, membGenArgs, callArgs); Value outArg3 ])) when
            List.isMultiple callArgs && outArg1.IsCompilerGenerated && outArg1 = outArg3
            ->
            match List.splitLast callArgs with
            | callArgs, AddressOf(Value outArg2) when outArg1 = outArg2 ->
                ValueSome(callee, memb, ownerGenArgs, membGenArgs, callArgs @ [ def ])
            | _ -> ValueNone
        | _ -> ValueNone

    /// This matches the boilerplate generated for TryGetValue/TryParse/DivRem (--optimize+)
    [<return: Struct>]
    let (|ByrefArgToTupleOptimizedIf|_|) =
        function
        | Let((outArg1, (DefaultValue _ as def), _),
              IfThenElse(Call(callee, memb, ownerGenArgs, membGenArgs, callArgs), thenExpr, elseExpr)) when
            List.isMultiple callArgs && outArg1.IsCompilerGenerated
            ->
            match List.splitLast callArgs with
            | callArgs, AddressOf(Value outArg2) when outArg1 = outArg2 ->
                ValueSome(outArg1, callee, memb, ownerGenArgs, membGenArgs, callArgs @ [ def ], thenExpr, elseExpr)
            | _ -> ValueNone
        | _ -> ValueNone

    /// This matches another boilerplate generated for TryGetValue/TryParse/DivRem (--optimize+)
    [<return: Struct>]
    let (|ByrefArgToTupleOptimizedTree|_|) =
        function
        | Let((outArg1, (DefaultValue _ as def), _),
              DecisionTree(IfThenElse(Call(callee, memb, ownerGenArgs, membGenArgs, callArgs), thenExpr, elseExpr),
                           targetsExpr)) when List.isMultiple callArgs && outArg1.IsCompilerGenerated ->
            match List.splitLast callArgs with
            | callArgs, AddressOf(Value outArg2) when outArg1 = outArg2 ->
                ValueSome(
                    outArg1,
                    callee,
                    memb,
                    ownerGenArgs,
                    membGenArgs,
                    callArgs @ [ def ],
                    thenExpr,
                    elseExpr,
                    targetsExpr
                )
            | _ -> ValueNone
        | _ -> ValueNone

    /// This matches another boilerplate generated for TryGetValue/TryParse/DivRem (--crossoptimize-)
    [<return: Struct>]
    let (|ByrefArgToTupleOptimizedLet|_|) =
        function
        | Let((outArg1, (DefaultValue _ as def), _),
              Let((arg_0, Call(callee, memb, ownerGenArgs, membGenArgs, callArgs), _), restExpr)) when
            List.isMultiple callArgs && outArg1.IsCompilerGenerated
            ->
            match List.splitLast callArgs with
            | callArgs, AddressOf(Value outArg2) when outArg1 = outArg2 ->
                ValueSome(arg_0, outArg1, callee, memb, ownerGenArgs, membGenArgs, callArgs @ [ def ], restExpr)
            | _ -> ValueNone
        | _ -> ValueNone

    /// This matches the boilerplate generated to wrap .NET events from F#
    [<return: Struct>]
    let (|CreateEvent|_|) =
        function
        | Call(None,
               createEvent,
               _,
               _,
               [ Lambda(_eventDelegate, Call(Some callee, addEvent, [], [], [ Value _eventDelegate' ]))
                 Lambda(_eventDelegate2, Call(Some _callee2, _removeEvent, [], [], [ Value _eventDelegate2' ]))
                 Lambda(_callback,
                        NewDelegate(_,
                                    Lambda(_delegateArg0,
                                           Lambda(_delegateArg1,
                                                  Application(Value _callback',
                                                              [],
                                                              [ Value _delegateArg0'; Value _delegateArg1' ]))))) ]) when
            createEvent.FullName = Types.createEvent
            ->
            let eventName = addEvent.CompiledName.Replace("add_", "")

            match addEvent.DeclaringEntity with
            | Some klass ->
                klass.MembersFunctionsAndValues
                |> Seq.tryFind (fun m -> m.LogicalName = eventName)
                |> function
                    | Some memb -> ValueSome(callee, memb)
                    | _ -> ValueNone
            | _ -> ValueNone
        | _ -> ValueNone

    [<return: Struct>]
    let (|ConstructorCall|_|) =
        function
        | NewObject(baseCall, genArgs, baseArgs) -> ValueSome(baseCall, genArgs, baseArgs)
        | Call(None, baseCall, genArgs1, genArgs2, baseArgs) when baseCall.IsConstructor ->
            ValueSome(baseCall, genArgs1 @ genArgs2, baseArgs)
        | _ -> ValueNone

    [<return: Struct>]
    let (|OptimizedOperator|_|) (com: Compiler) fsExpr =
        if com.Options.OptimizeFSharpAst then
            match fsExpr with
            // work-around for optimized string operator (Operators.string)
            | Let((var, Call(None, memb, _, membArgTypes, membArgs), _),
                  DecisionTree(IfThenElse(_, _, IfThenElse(TypeTest(tt, Value vv), _, _)), _)) when
                var.FullName = "matchValue"
                && memb.FullName = "Microsoft.FSharp.Core.Operators.box"
                && vv.FullName = "matchValue"
                && (getFsTypeFullName tt) = "System.IFormattable"
                ->
                ValueSome(memb, None, "toString", membArgTypes, membArgs)
            // work-around for optimized hash operator (Operators.hash)
            | Call(Some expr, memb, _, [], [ Call(None, comp, [], [], []) ]) when
                memb.FullName.EndsWith(".GetHashCode", StringComparison.Ordinal)
                && comp.FullName = "Microsoft.FSharp.Core.LanguagePrimitives.GenericEqualityERComparer"
                ->
                ValueSome(memb, Some comp, "GenericHash", [ expr.Type ], [ expr ])
            // work-around for optimized equality operator (Operators.(=))
            | Call(Some e1, memb, _, [], [ Coerce(t2, e2); Call(None, comp, [], [], []) ]) when
                memb.FullName.EndsWith(".Equals", StringComparison.Ordinal)
                && t2.HasTypeDefinition
                && t2.TypeDefinition.CompiledName = "obj"
                && comp.FullName = "Microsoft.FSharp.Core.LanguagePrimitives.GenericEqualityComparer"
                ->
                ValueSome(memb, Some comp, "GenericEquality", [ e1.Type; e2.Type ], [ e1; e2 ])
            | _ -> ValueNone
        else
            ValueNone

    let inline (|FableType|) _com (ctx: Context) t = TypeHelpers.makeType ctx.GenericArgs t

module TypeHelpers =
    open Helpers
    open Patterns

    let genParamName (genParam: FSharpGenericParameter) =
        // Sometimes the names of user-declared and compiler-generated clash, see #1900 and https://github.com/dotnet/fsharp/issues/13062
        let name = genParam.Name.Replace("?", "$")

        let name =
            if genParam.IsCompilerGenerated then
                "$" + name
            else
                name

        match Compiler.Language with
        // In Dart we cannot have the same generic name as a variable or argument, so we add $ to reduce the probabilities of conflict
        // Other solutions would be to add generic names to the name deduplication context or enforce Dart case conventions:
        // Pascal case for types and camel case for variables
        | Dart -> "$" + name
        | _ -> name

    let resolveGenParam withConstraints ctxTypeArgs (genParam: FSharpGenericParameter) =
        let name = genParamName genParam

        match Map.tryFind name ctxTypeArgs with
        | None ->
            let constraints =
                if withConstraints then
                    FsGenParam.Constraints genParam |> Seq.toList
                else
                    []

            Fable.GenericParam(name, genParam.IsMeasure, constraints)
        | Some typ -> typ

    let resolveTypeLambdaGenArgs (ctx: Context) genArgs lambda =
        match lambda with
        | FSharpExprPatterns.Lambda(arg, body) -> ctx // leave lambda context as is
        | _ ->
            // if not a lambda, resolve the type args not already in context to Fable.Any
            let newGenArgs = genArgs |> List.map (fun arg -> genParamName arg, Fable.Any)

            let newCtxGenArgs =
                (ctx.GenericArgs, newGenArgs)
                ||> List.fold (fun map (k, v) ->
                    if Map.containsKey k map then
                        map
                    else
                        Map.add k v map
                )

            { ctx with GenericArgs = newCtxGenArgs }

    // Filter measure generic arguments here? (for that we need to pass the compiler, which needs a bigger refactoring)
    // Currently for Dart we're doing it in the Fable2Dart step
    let makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs (genArgs: FSharpType seq) =
        genArgs
        |> Seq.mapToList (fun genArg ->
            if genArg.IsGenericParameter then
                resolveGenParam withConstraints ctxTypeArgs genArg.GenericParameter
            else
                makeTypeWithConstraints withConstraints ctxTypeArgs genArg
        )

    let makeTypeGenArgs ctxTypeArgs (genArgs: FSharpType seq) =
        makeTypeGenArgsWithConstraints true ctxTypeArgs genArgs

    let makeTypeFromDelegate withConstraints ctxTypeArgs (genArgs: IList<FSharpType>) (tdef: FSharpEntity) =
        let invokeArgs () =
            let invokeMember =
                tdef.MembersFunctionsAndValues |> Seq.find (fun f -> f.DisplayName = "Invoke")

            invokeMember.CurriedParameterGroups[0] |> Seq.map (fun p -> p.Type), invokeMember.ReturnParameter.Type

        let argTypes, returnType =
            try
                // tdef.FSharpDelegateSignature doesn't work with System.Func & friends
                if tdef.IsFSharp then
                    tdef.FSharpDelegateSignature.DelegateArguments |> Seq.map snd,
                    tdef.FSharpDelegateSignature.DelegateReturnType
                else
                    invokeArgs ()
            with _ ->
                invokeArgs ()

        let genArgs =
            Seq.zip (tdef.GenericParameters |> Seq.map genParamName) genArgs |> Map

        let resolveType (t: FSharpType) =
            if t.IsGenericParameter then
                Map.find (genParamName t.GenericParameter) genArgs
            else
                t

        let returnType =
            returnType |> resolveType |> makeTypeWithConstraints withConstraints ctxTypeArgs

        let argTypes =
            argTypes
            |> Seq.map (resolveType >> makeTypeWithConstraints withConstraints ctxTypeArgs)
            |> Seq.toList
            |> function
                | [ Fable.Unit ] -> []
                | argTypes -> argTypes

        Fable.DelegateType(argTypes, returnType)

    let numberTypes =
        dict
            [
                Types.int8, Int8
                Types.uint8, UInt8
                Types.int16, Int16
                Types.uint16, UInt16
                Types.int32, Int32
                Types.uint32, UInt32
                Types.int64, Int64
                Types.uint64, UInt64
                Types.int128, Int128
                Types.uint128, UInt128
                Types.nativeint, NativeInt
                Types.unativeint, UNativeInt
                Types.float16, Float16
                Types.float32, Float32
                Types.float64, Float64
                Types.decimal, Decimal
                Types.bigint, BigInt
            ]

    let numbersWithMeasure =
        dict
            [
                "Microsoft.FSharp.Core.sbyte`1", Int8
                "Microsoft.FSharp.Core.byte`1", UInt8
                "FSharp.UMX.byte`1", UInt8
                "Microsoft.FSharp.Core.int16`1", Int16
                "Microsoft.FSharp.Core.uint16`1", UInt16
                "Microsoft.FSharp.Core.int`1", Int32
                "Microsoft.FSharp.Core.uint`1", UInt32
                "Microsoft.FSharp.Core.int64`1", Int64
                "Microsoft.FSharp.Core.uint64`1", UInt64
                "FSharp.UMX.uint64`1", UInt64
                "Microsoft.FSharp.Core.nativeint`1", NativeInt
                "Microsoft.FSharp.Core.unativeint`1", UNativeInt
                "Microsoft.FSharp.Core.float32`1", Float32
                "Microsoft.FSharp.Core.float`1", Float64
                "Microsoft.FSharp.Core.decimal`1", Decimal
            ]

    // FCS doesn't expose the abbreviated type of a MeasureAnnotatedAbbreviation,
    // so we need to hard-code FSharp.UMX types
    let runtimeTypesWithMeasure =
        dict
            [
                // fickl: Fickl.Core's branded primitives
                "Fickl.Core.Brands.string`1", Choice1Of2 Fable.String
                "Fickl.Core.Brands.bool`1", Choice1Of2 Fable.Boolean
                "Fickl.Core.Brands.char`1", Choice1Of2 Fable.Char
                "FSharp.UMX.bool`1", Choice1Of2 Fable.Boolean
                "FSharp.UMX.string`1", Choice1Of2 Fable.String
                "FSharp.UMX.Guid`1", Choice2Of2 Types.guid
                "FSharp.UMX.TimeSpan`1", Choice2Of2 Types.timespan
                "FSharp.UMX.TimeOnly`1", Choice2Of2 Types.timeOnly
                "FSharp.UMX.DateTime`1", Choice2Of2 Types.datetime
                "FSharp.UMX.DateTimeOffset`1", Choice2Of2 Types.datetimeOffset
                "FSharp.UMX.DateOnly`1", Choice2Of2 Types.dateOnly
            ]

    let private getMeasureFullName (genArgs: IList<FSharpType>) =
        if genArgs.Count > 0 then
            // TODO: Check it's effectively measure?
            // TODO: Raise error if we cannot get the measure fullName?
            match tryDefinition genArgs[0] with
            | Some(_, Some fullName) ->
                // Not sure why, but when precompiling F# changes measure types to MeasureProduct<'M, MeasureOne>
                match fullName with
                | Types.measureProduct2 ->
                    match
                        (nonAbbreviatedType genArgs[0]).GenericArguments
                        |> Seq.map (tryDefinition >> Option.bind snd)
                        |> List.ofSeq
                    with
                    // TODO: generalize it to support aggregate units such as <m/s> or more complex
                    | [ Some measure; Some Types.measureOne ] -> measure
                    | _ -> fullName
                | _ -> fullName
            | _ -> Naming.unknown
        else
            Naming.unknown

    let private makeDeclaredType assemblyName genArgs fullName =
        let entRef: Fable.EntityRef =
            {
                FullName = fullName
                Path = Fable.CoreAssemblyName assemblyName
            }

        Fable.DeclaredType(entRef, genArgs)

    let private makeRuntimeType genArgs fullName =
        makeDeclaredType "System.Runtime" genArgs fullName

    let private makeFSharpCoreType genArgs fullName =
        makeDeclaredType "FSharp.Core" genArgs fullName

    let private makeRuntimeTypeWithMeasure (genArgs: IList<FSharpType>) fullName =
        let genArgs = [ getMeasureFullName genArgs |> Fable.Measure ]
        makeRuntimeType genArgs fullName

    let makeTypeFromDef withConstraints ctxTypeArgs (genArgs: IList<FSharpType>) (tdef: FSharpEntity) =
        if tdef.IsArrayType then
            let genArg =
                makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs |> List.head

            match Compiler.Language, tdef.ArrayRank with
            // fickl: a `'T[,]` is an array of rows, and each row is a plain JS array whatever the element type
            | (JavaScript | TypeScript), 2 -> Fable.Array(Fable.Array(genArg, Fable.ResizeArray), Fable.MutableArray)
            | _ -> Fable.Array(genArg, Fable.MutableArray)
        elif tdef.IsDelegate then
            makeTypeFromDelegate withConstraints ctxTypeArgs genArgs tdef
        elif tdef.IsEnum then
            // F# seems to include a field with this name in the underlying type
            let numberKind =
                tdef.FSharpFields
                |> Seq.tryPick (fun fi ->
                    match fi.Name with
                    | "value__" when fi.FieldType.HasTypeDefinition ->
                        match FsEnt.FullName fi.FieldType.TypeDefinition with
                        | DicContains numberTypes kind -> Some kind
                        | _ -> None
                    | _ -> None
                )
                |> Option.defaultValue Int32

            let info = FsEnt.Ref tdef |> Fable.NumberInfo.IsEnum
            Fable.Number(numberKind, info)
        else
            match FsEnt.FullName tdef with
            // Fable "primitives"
            | Types.object -> Fable.Any
            | Types.unit -> Fable.Unit
            | Types.bool -> Fable.Boolean
            | Types.char -> Fable.Char
            | Types.string -> Fable.String
            | Types.regex -> Fable.Regex
            | Types.type_ -> Fable.MetaType
            | Types.nullable ->
                Fable.Nullable(makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs |> List.head, true)
            | Types.valueOption ->
                Fable.Option(makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs |> List.head, true)
            | Types.option ->
                Fable.Option(makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs |> List.head, false)
            | Types.resizeArray ->
                Fable.Array(
                    makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs |> List.head,
                    Fable.ResizeArray
                )
            | Types.list ->
                makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs
                |> List.head
                |> Fable.List
            | DicContains numberTypes kind -> Fable.Number(kind, Fable.NumberInfo.Empty)
            | DicContains numbersWithMeasure kind ->
                let info = getMeasureFullName genArgs |> Fable.NumberInfo.IsMeasure

                Fable.Number(kind, info)
            | DicContains runtimeTypesWithMeasure choice ->
                match choice with
                | Choice1Of2 t -> t
                | Choice2Of2 fullName -> makeRuntimeTypeWithMeasure genArgs fullName
            | fullName when tdef.IsMeasure -> Fable.Measure fullName
            // A `[<StringEnum>]` value *is* a string at runtime, so the type follows the
            // representation. Not on JavaScript and TypeScript, which keep the declared type for
            // reflection (see `Replacements.(|StringEnumType|_|)`), and not on
            // Beam, where the cases compile to atoms instead of binaries (see
            // `transformStringEnumAsAtom`) — calling it a string there would make `string x`
            // erase to a no-op and hand an atom to code expecting a binary.
            | _ when
                hasAttrib Atts.stringEnum tdef.Attributes
                && Compiler.Language <> TypeScript
                && Compiler.Language <> JavaScript
                && Compiler.Language <> Beam
                ->
                Fable.String
            | _ ->
                let genArgs = makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs genArgs

                Fable.DeclaredType(FsEnt.Ref tdef, genArgs)

    let rec makeTypeWithConstraints withConstraints (ctxTypeArgs: Map<string, Fable.Type>) (NonAbbreviatedType t) =
        let typ =
            // Generic parameter (try to resolve for inline functions)
            if t.IsGenericParameter then
                resolveGenParam withConstraints ctxTypeArgs t.GenericParameter
            // Tuple
            elif t.IsTupleType then
                let genArgs =
                    makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs t.GenericArguments

                Fable.Tuple(genArgs, t.IsStructTupleType)
            // Function
            elif t.IsFunctionType then
                let argType =
                    makeTypeWithConstraints withConstraints ctxTypeArgs t.GenericArguments[0]

                let returnType =
                    makeTypeWithConstraints withConstraints ctxTypeArgs t.GenericArguments[1]

                Fable.LambdaType(argType, returnType)
            elif t.IsAnonRecordType then
                let genArgs =
                    makeTypeGenArgsWithConstraints withConstraints ctxTypeArgs t.GenericArguments

                let fields = t.AnonRecordTypeDetails.SortedFieldNames

                let isStruct =
                    match t.BaseType with
                    | Some typ -> (getFsTypeFullName typ) = Types.valueType
                    | None -> false

                Fable.AnonymousRecordType(fields, genArgs, isStruct)
            elif t.HasTypeDefinition then
                // No support for provided types when compiling FCS+Fable to JS
#if !FABLE_COMPILER
                // TODO: Discard provided generated types too?
                if t.TypeDefinition.IsProvidedAndErased then
                    Fable.Any
                else
#endif
                makeTypeFromDef withConstraints ctxTypeArgs t.GenericArguments t.TypeDefinition
            elif t.IsMeasureType then
                Fable.Measure ""
            else
                Fable.Any // failwithf "Unexpected non-declared F# type: %A" t

        if
            Compiler.CheckNulls && t.HasNullAnnotation // || t.IsNullAmbivalent
        then
            Fable.Nullable(typ, false)
        else
            typ

    let makeType (ctxTypeArgs: Map<string, Fable.Type>) t =
        makeTypeWithConstraints true ctxTypeArgs t

    let tryGetBaseEntity (tdef: FSharpEntity) : (FSharpEntity * IList<FSharpType>) option =
        match tdef.BaseType with
        | Some(TypeDefinition baseEnt as baseType) when baseEnt.TryFullName <> Some Types.object ->
            Some(baseEnt, baseType.GenericArguments)
        | _ -> None

    let rec tryFindBaseEntity (filter: FSharpEntity -> bool) (tdef: FSharpEntity) =
        tryGetBaseEntity tdef
        |> Option.bind (fun (baseEnt, _) ->
            if filter baseEnt then
                Some baseEnt
            else
                tryFindBaseEntity filter baseEnt
        )

    let getArgTypes _com (memb: FSharpMemberOrFunctionOrValue) =
        // FSharpParameters don't contain the `this` arg
        Seq.concat memb.CurriedParameterGroups
        // The F# compiler "untuples" the args in methods
        |> Seq.map (fun x -> makeType Map.empty x.Type)
        |> Seq.toList

    let isAbstract (ent: FSharpEntity) =
        hasAttrib Atts.abstractClass ent.Attributes

    let tryGetXmlDoc =
        function
        | FSharpXmlDoc.FromXmlText(xmlDoc) -> xmlDoc.GetXmlText() |> Some
        | _ -> None

    let tryGetInterfaceTypeFromMethod (memb: FSharpMemberOrFunctionOrValue) =
        if
            memb.IsOverrideOrExplicitInterfaceImplementation
            && memb.ImplementedAbstractSignatures.Count > 0
        then
            nonAbbreviatedType memb.ImplementedAbstractSignatures[0].DeclaringType |> Some
        else
            None

    let tryGetInterfaceDefinitionFromMethod (memb: FSharpMemberOrFunctionOrValue) =
        if
            memb.IsOverrideOrExplicitInterfaceImplementation
            && memb.ImplementedAbstractSignatures.Count > 0
        then
            let t = nonAbbreviatedType memb.ImplementedAbstractSignatures[0].DeclaringType

            if t.HasTypeDefinition then
                Some t.TypeDefinition
            else
                None
        else
            None

    let tryFindMember (ent: Fable.Entity) genArgs compiledName isInstance (argTypes: Fable.Type list) =
        match ent with
        | :? FsEnt as entity -> entity.TryFindMember(compiledName, isInstance, List.toArray argTypes, genArgs) //, searchHierarchy=true)
        | _ -> None

    /// Like `tryFindMember`, but for a call the F# compiler has already checked: when no overload has the
    /// argument types, takes one whose `obj` parameters receive the arguments that do not match.
    let tryFindMemberOfCheckedCall (ent: Fable.Entity) genArgs compiledName isInstance (argTypes: Fable.Type list) =
        match ent with
        | :? FsEnt as entity ->
            entity.TryFindMember(compiledName, isInstance, List.toArray argTypes, genArgs, objParamAcceptsAny = true)
        | _ -> None

    let tryFindAbstractMember
        (com: IFableCompiler)
        (ent: FSharpEntity)
        (compiledName: string)
        (isInstance: bool)
        (argTypes: Fable.Type array option)
        =
        let entRef = FsEnt.Ref ent

        com.TryGetEntity(entRef)
        |> Option.bind (fun ent ->
            match ent with
            | :? FsEnt as entity ->
                entity.TryFindMember(compiledName, isInstance, ?argTypes = argTypes, requireDispatchSlot = true)
            | _ -> None
        )

    /// Names of the type variables left unsolved by type inference (FCS names them `?` plus a stamp)
    let rec getUnsolvedGenericParams (types: FSharpType list) : string list =
        types
        |> List.collect (fun t ->
            if t.IsGenericParameter then
                if t.GenericParameter.Name.StartsWith("?", StringComparison.Ordinal) then
                    [ genParamName t.GenericParameter ]
                else
                    []
            else
                // FCS throws for the types it gives no arguments to, a measure variable for one
                let genArgs =
                    try
                        List.ofSeq t.GenericArguments
                    with _ ->
                        []

                getUnsolvedGenericParams genArgs
        )

    let tryFindWitness (ctx: Context) argTypes isInstance traitName =
        ctx.Witnesses
        |> List.tryFind (fun w ->
            w.TraitName = traitName
            && w.IsInstance = isInstance
            && listEquals (typeEquals false) argTypes w.ArgTypes
        )

    // Enhanced version that handles multiple witnesses for the same trait
    // by using source type information to pick the correct one
    let tryFindWitnessWithSourceTypes (ctx: Context) sourceTypes argTypes isInstance traitName =
        let matchingWitnesses =
            ctx.Witnesses
            |> List.filter (fun w ->
                w.TraitName = traitName
                && w.IsInstance = isInstance
                && listEquals (typeEquals false) argTypes w.ArgTypes
            )

        match matchingWitnesses with
        | [] -> None
        | [ single ] -> Some single
        | multiple ->
            // Multiple witnesses match by trait name and arg types.
            // Use the source type to derive the original generic parameter name, then find
            // the witness tagged with that name.
            //
            // Two cases:
            // 1. sourceTypes contains a raw GenericParam (e.g. when compiling an inline function
            //    whose body is not yet specialized): extract the param name directly.
            // 2. sourceTypes contains a resolved DeclaredType (e.g. 'b was resolved to TestTypeB
            //    via ctx.GenericArgs before being passed here): reverse-lookup in ctx.GenericArgs
            //    to recover the original param name ("b").
            let genParamName =
                match sourceTypes with
                | [ Fable.GenericParam(name, _, _) ] -> Some name
                | [ resolvedType ] ->
                    // Reverse-lookup: find the generic param name whose resolved type matches
                    ctx.GenericArgs
                    |> Map.tryFindKey (fun _paramName paramType -> typeEquals false paramType resolvedType)
                | _ -> None

            multiple
            |> List.tryFind (fun w ->
                match genParamName, w.GenericParamName with
                | Some gpName, Some wGpName -> gpName = wGpName
                | _ -> false
            )
            |> Option.orElse (List.tryHead multiple)

module Identifiers =
    open Helpers
    open TypeHelpers

    let isMutableOrByRefValue (fsRef: FSharpMemberOrFunctionOrValue) =
        (fsRef.IsMutable || isByRefValue fsRef)
        && not (
            fsRef.IsCompilerGenerated
            && (fsRef.CompiledName = "copyOfStruct" || fsRef.CompiledName = "inputRecord")
        )

    let makeIdentFrom (com: IFableCompiler) (ctx: Context) (fsRef: FSharpMemberOrFunctionOrValue) : Fable.Ident =
        let part = Naming.NoMemberPart

        let name =
            // The F# compiler sometimes adds a numeric suffix. Remove it because it's not deterministic.
            // See https://github.com/fable-compiler/Fable/issues/2869#issuecomment-1169574962
            if fsRef.IsCompilerGenerated then
                // Regex.Replace(fsRef.CompiledName, @"\d+$", "", RegexOptions.Compiled)
                fsRef.CompiledName.TrimEnd([| '0'; '1'; '2'; '3'; '4'; '5'; '6'; '7'; '8'; '9' |])
            else
                fsRef.CompiledName

        let sanitizedName =
            match com.Options.Language with
            | Python ->
                let name = Fable.Py.Naming.toPythonNaming name

                Fable.Py.Naming.sanitizeIdent
                    (fun name -> isUsedName ctx name || Fable.Py.Naming.pyBuiltins.Contains name)
                    name
                    part
            | Rust -> Naming.sanitizeRustIdent (isUsedName ctx) (name |> cleanNameAsRustIdentifier) part
            | Dart -> Naming.sanitizeDartIdent (isUsedName ctx) name part
            | _ -> Naming.sanitizeJsIdent (isUsedName ctx) name part

        let isMutable =
            match com.Options.Language with
            | Rust -> isMutableOrByRefValue fsRef // non-compiler-generated mutable or byref value
            | _ -> fsRef.IsMutable

        ctx.UsedNamesInDeclarationScope.Add(sanitizedName) |> ignore
        let r = makeRange fsRef.DeclarationLocation

        let r =
            SourceLocation.Create(start = r.start, ``end`` = r.``end``, ?file = r.File, displayName = fsRef.DisplayName)

        {
            Name = sanitizedName
            Type = makeType ctx.GenericArgs fsRef.FullType
            IsThisArgument = fsRef.IsMemberThisValue
            IsCompilerGenerated = fsRef.IsCompilerGenerated
            IsMutable = isMutable
            Range = Some r
            IsInlineIfLambda =
                fsRef.Attributes
                |> Seq.exists (fun attr -> attr.AttributeType.FullName = Atts.inlineIfLambda)
        }

    let putIdentInScope com ctx (fsRef: FSharpMemberOrFunctionOrValue) value : Context * Fable.Ident =
        let ident = makeIdentFrom com ctx fsRef
        { ctx with Scope = (Some fsRef, ident, value) :: ctx.Scope }, ident

    let (|PutIdentInScope|) com ctx fsRef = putIdentInScope com ctx fsRef None

    /// Builds a counted loop for `for ident in start .. step .. stop do body` with a constant
    /// step other than ±1, which `Fable.ForLoop` cannot express:
    /// `let mutable counter = start in let limit = stop in while counter <= limit do let ident = counter in body; counter <- counter + step`.
    /// The loop variable is bound inside the body so each iteration's closures capture their own value.
    /// The counter is a float, so stepping past the int32 range ends the loop instead of wrapping around.
    let makeConstStepLoop com ctx r (ident: Fable.Ident) (start: Fable.Expr) (step: int) (stop: Fable.Expr) body =
        let counterType = Fable.Number(Float64, Fable.NumberInfo.Empty)

        let counter =
            { makeTypedIdent counterType (getIdentUniqueName com ctx ident.Name) with IsMutable = true }

        let limit = getIdentUniqueName com ctx "limit" |> makeTypedIdent stop.Type
        let counterExpr = Fable.IdentExpr counter

        let guardOp =
            if step > 0 then
                BinaryLessOrEqual
            else
                BinaryGreaterOrEqual

        // `-step` overflows for Int32.MinValue, which is then added as it is
        let stepOp, stepSize =
            if step < 0 && step <> System.Int32.MinValue then
                BinaryMinus, -step
            else
                BinaryPlus, step

        let next = makeBinOp None counterType counterExpr (makeIntConst stepSize) stepOp

        let body =
            Fable.Let(
                ident,
                counterExpr,
                Fable.Sequential [ body; Fable.Set(counterExpr, Fable.ValueSet, counterType, next, None) ]
            )

        let loop =
            makeWhileLoop r (makeEqOp None counterExpr (Fable.IdentExpr limit) guardOp) body

        Fable.Let(counter, start, Fable.Let(limit, stop, loop))

    let identWithRange r (ident: Fable.Ident) =
        let originalName = ident.Range |> Option.bind (fun r -> r.identifierName)

        { ident with Range = r |> Option.map (fun r -> { r with identifierName = originalName }) }

    let tryGetValueFromScope (ctx: Context) (fsRef: FSharpMemberOrFunctionOrValue) =
        ctx.Scope
        |> List.tryPick (fun (fsRef', _ident, value) ->
            fsRef' |> Option.filter fsRef.Equals |> Option.bind (fun _ -> value)
        )

    let tryGetIdentFromScopeIf (ctx: Context) r typ predicate =
        ctx.Scope
        |> List.tryPick (fun (fsRef, ident, _) ->
            fsRef
            |> Option.filter predicate
            |> Option.map (fun _ ->
                let ident = identWithRange r ident

                let ident =
                    match typ with
                    | Some t -> { ident with Type = t }
                    | None -> ident

                Fable.IdentExpr ident
            )
        )

    /// Get corresponding identifier to F# value in current scope
    let tryGetIdentFromScope (ctx: Context) r typ (fsRef: FSharpMemberOrFunctionOrValue) =
        tryGetIdentFromScopeIf ctx r typ fsRef.Equals

    let getDeclaredIdentNames (expr: Fable.Expr) =
        let names = HashSet<string>()

        let rec loop (e: Fable.Expr) =
            let declared: Fable.Ident list =
                match e with
                | Fable.Let(i, _, _)
                | Fable.Lambda(i, _, _)
                | Fable.ForLoop(i, _, _, _, _, _)
                | Fable.TryCatch(_, Some(i, _), _, _) -> [ i ]
                | Fable.LetRec(bindings, _) -> List.map fst bindings
                | Fable.Delegate(args, _, _, _) -> args
                | Fable.DecisionTree(_, targets) -> List.collect fst targets
                | Fable.ObjectExpr(members, _, _) -> List.collect (fun (m: Fable.ObjectExprMember) -> m.Args) members
                | _ -> []

            for i in declared do
                names.Add(i.Name) |> ignore

            match e with
            | Fable.Unresolved(Fable.UnresolvedTraitCall(argExprs = argExprs), _, _) -> argExprs
            | Fable.Unresolved(Fable.UnresolvedInlineCall(_, _, callee, info), _, _) ->
                Option.toList callee @ Option.toList info.ThisArg @ info.Args
            | Fable.Unresolved(Fable.UnresolvedReplaceCall(thisArg, args, _, _), _, _) -> Option.toList thisArg @ args
            | e -> getSubExpressions e
            |> List.iter loop

        loop expr
        set names

module Util =
    open Helpers
    open Patterns
    open TypeHelpers
    open Identifiers

    /// fickl: `Fickl.Core.unknown`, an abbreviation of `obj` that TypeScript annotations write as `unknown`.
    /// The abbreviation survives in FCS signatures, while the Fable type of a value is `Any` like any `obj`.
    module TsUnknown =
        [<Literal>]
        let private fullName = "Fickl.Core.unknown"

        let private isUnknownEntity (ent: FSharpEntity) =
            ent.IsFSharpAbbreviation
            && (ent.TryFullName = Some fullName
                || ent.Attributes
                   |> Seq.exists (fun att -> att.AttributeType.TryFullName = Some Atts.ficklUnknownType))

        /// The type is `unknown`, or an abbreviation of it.
        /// FCS reports a definition for some types, such as measure abbreviations, that it then cannot give
        let private tryTypeDefinition (t: FSharpType) =
            if t.HasTypeDefinition then
                try
                    Some t.TypeDefinition
                with _ ->
                    None
            else
                None

        /// The type an abbreviation stands for, unless FCS gives the abbreviation back for it, as it does for some
        let private tryAbbreviated (t: FSharpType) =
            if t.IsAbbreviation then
                let abbreviated = t.AbbreviatedType

                match tryTypeDefinition t, tryTypeDefinition abbreviated with
                | Some def, Some abbreviatedDef when def = abbreviatedDef -> None
                | _ -> Some abbreviated
            else
                None

        let rec isUnknown (t: FSharpType) =
            t.IsAbbreviation
            && ((tryTypeDefinition t |> Option.exists isUnknownEntity)
                || tryAbbreviated t |> Option.exists isUnknown)

        let rec contains (t: FSharpType) =
            isUnknown t
            || (not t.IsGenericParameter
                && not t.IsMeasureType
                && (try
                        t.GenericArguments |> Seq.exists contains
                    with _ ->
                        false))

        /// Where the F# type says `unknown`, the Fable type for an annotation is a type parameter named
        /// `unknown`, which the TypeScript printer writes as is. Elsewhere the type is unchanged.
        let rec markType (fsType: FSharpType) (t: Fable.Type) : Fable.Type =
            let mark (fsTypes: FSharpType seq) (ts: Fable.Type list) =
                let fsTypes = List.ofSeq fsTypes

                if List.length fsTypes = List.length ts then
                    List.map2 markType fsTypes ts |> Some
                else
                    None

            let rec curriedArgs n (fsType: FSharpType) =
                if n = 0 then
                    Some([], fsType)
                elif fsType.IsFunctionType then
                    curriedArgs (n - 1) fsType.GenericArguments[1]
                    |> Option.map (fun (args, ret) -> fsType.GenericArguments[0] :: args, ret)
                else
                    tryAbbreviated fsType |> Option.bind (curriedArgs n)

            if isUnknown fsType then
                Fable.GenericParam("unknown", false, [])
            elif not (contains fsType) then
                t
            else
                match t with
                | Fable.LambdaType(argType, returnType) ->
                    match curriedArgs 1 fsType with
                    | Some([ fsArg ], fsReturn) ->
                        Fable.LambdaType(markType fsArg argType, markType fsReturn returnType)
                    | _ -> t
                | Fable.DelegateType(argTypes, returnType) ->
                    match curriedArgs argTypes.Length fsType with
                    | Some(fsArgs, fsReturn) ->
                        match mark fsArgs argTypes with
                        | Some argTypes -> Fable.DelegateType(argTypes, markType fsReturn returnType)
                        | None -> t
                    | None -> t
                | Fable.Option(genArg, isStruct) ->
                    mark fsType.GenericArguments [ genArg ]
                    |> Option.map (fun gs -> Fable.Option(gs.Head, isStruct))
                    |> Option.defaultValue t
                | Fable.Array(genArg, kind) ->
                    mark fsType.GenericArguments [ genArg ]
                    |> Option.map (fun gs -> Fable.Array(gs.Head, kind))
                    |> Option.defaultValue t
                | Fable.List genArg ->
                    mark fsType.GenericArguments [ genArg ]
                    |> Option.map (fun gs -> Fable.List gs.Head)
                    |> Option.defaultValue t
                | Fable.Tuple(genArgs, isStruct) ->
                    mark fsType.GenericArguments genArgs
                    |> Option.map (fun gs -> Fable.Tuple(gs, isStruct))
                    |> Option.defaultValue t
                | Fable.DeclaredType(entRef, genArgs) ->
                    mark fsType.GenericArguments genArgs
                    |> Option.map (fun gs -> Fable.DeclaredType(entRef, gs))
                    |> Option.defaultValue t
                | _ -> t

        /// The F# member behind a Fable member, when it was compiled from F#.
        let tryFSharpMember (memb: Fable.MemberFunctionOrValue) =
            match memb with
            | :? FsMemberFunctionOrValue as m -> Some m.FSharpMemberOrFunctionOrValue
            | _ -> None

        /// The F# types of a member's parameters, in the order of its Fable arguments without `this`;
        /// None when they do not line up, as when a tuple parameter is spread.
        let tryParameterTypes (memb: FSharpMemberOrFunctionOrValue) (argCount: int) =
            let fsTypes =
                memb.CurriedParameterGroups
                |> Seq.concat
                |> Seq.map (fun p -> p.Type)
                |> List.ofSeq

            let fsTypes =
                match fsTypes with
                | [ t ] when
                    argCount = 0
                    && tryTypeDefinition (nonAbbreviatedType t)
                       |> Option.exists (fun def -> def.TryFullName = Some Types.unit)
                    ->
                    []
                | _ -> fsTypes

            if List.length fsTypes = argCount then
                Some fsTypes
            else
                None

        let returnsUnknown (memb: Fable.MemberFunctionOrValue) =
            tryFSharpMember memb |> Option.exists (fun m -> contains m.ReturnParameter.Type)

    /// fickl: an F# type abbreviation is declared in TypeScript as a type alias of the type it stands for (#155).
    /// The abbreviation has no entity of its own in the Fable AST, so its declaration travels as a tagged member
    /// declaration: the generated member's parameter types are the alias's type parameters, and its return type
    /// is the aliased type. Only Fable2Babel reads it, and only for TypeScript.
    module TsTypeAlias =
        [<Literal>]
        let Tag = "fickl-type-alias"

        [<Literal>]
        let PrivateTag = "fickl-type-alias-private"

        let isTypeAlias (com: Compiler) (ent: FSharpEntity) =
            (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
            && ent.IsFSharpAbbreviation
            && not ent.IsMeasure
            && not (
                ent.Attributes
                |> hasAttrib "Microsoft.FSharp.Core.MeasureAnnotatedAbbreviationAttribute"
            )

        /// The name the alias is declared with, mangled like the name of a class in the same place.
        let declarationName (com: Compiler) (ent: FSharpEntity) =
            // FCS gives an abbreviation no full name
            let fullName =
                match ent.DeclaringEntity, ent.Namespace with
                | Some declaring, _ -> FsEnt.FullName declaring + "." + ent.LogicalName
                | None, Some ns -> ns + "." + ent.LogicalName
                | None, None -> ent.LogicalName

            let entRef: Fable.EntityRef =
                {
                    FullName = fullName
                    Path =
                        ent.DeclarationLocation.FileName
                        |> Path.normalizePathAndEnsureFsExtension
                        |> Fable.SourcePath
                }

            getEntityDeclarationName com entRef

        let tryDeclaration (com: Compiler) (ent: FSharpEntity) : Fable.MemberDecl option =
            match declarationName com ent with
            | name when String.IsNullOrEmpty(name) -> None
            | name ->
                let genParams =
                    ent.GenericParameters
                    |> Seq.filter (fun p -> not p.IsMeasure)
                    |> Seq.map (fun p ->
                        Fable.GenericParam(genParamName p, false, FsGenParam.Constraints p |> Seq.toList)
                    )
                    |> Seq.toList

                let aliased =
                    makeType Map.empty ent.AbbreviatedType |> TsUnknown.markType ent.AbbreviatedType

                let isPrivate = ent.Accessibility.IsPrivate || typeIsHiddenBySignatureFile ent

                Some
                    {
                        Name = name
                        Args = []
                        Body = Fable.Value(Fable.UnitConstant, None)
                        MemberRef = Fable.GeneratedMember.Function(name, genParams, aliased, isInstance = false)
                        IsMangled = false
                        ImplementedSignatureRef = None
                        UsedNames = Set.empty
                        XmlDoc = tryGetXmlDoc ent.XmlDoc
                        Tags =
                            if isPrivate then
                                [ Tag; PrivateTag ]
                            else
                                [ Tag ]
                    }

    /// fickl: `[<NoOverloadSuffix>]` on an overloaded member would give its overloads one name
    let checkNoOverloadSuffix (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        match memb.DeclaringEntity with
        | Some ent when
            not memb.IsExtensionMember
            && hasNoOverloadSuffixOnMember memb
            && getOverloads ent memb > 1
            ->
            $"%s{memb.DisplayName} is overloaded, so [<NoOverloadSuffix>] would give its overloads the same name"
            |> addError com [] (Some(makeRange memb.DeclarationLocation))
        | _ -> ()

    let rec private isSameValueRead (expected: Fable.Expr) (actual: Fable.Expr) =
        match expected, actual with
        | Fable.IdentExpr i1, Fable.IdentExpr i2 -> i1.Name = i2.Name
        | Fable.Import(i1, _, _), Fable.Import(i2, _, _) -> i1.Selector = i2.Selector && i1.Path = i2.Path
        | Fable.Call(callee1, info1, _, _), Fable.Call(callee2, info2, _, _) ->
            List.isEmpty info1.Args
            && List.isEmpty info2.Args
            && Option.isNone info1.ThisArg
            && Option.isNone info2.ThisArg
            && isSameValueRead callee1 callee2
        | _ -> false

    let replaceValueRead (value: Fable.Expr) (replacement: Fable.Expr) (expr: Fable.Expr) =
        expr
        |> visitFromOutsideIn (fun e ->
            if isSameValueRead value e then
                Some replacement
            else
                None
        )

    let isUnitArg (ident: Fable.Ident) =
        ident.IsCompilerGenerated && ident.Type = Fable.Unit
    // && (ident.DisplayName.StartsWith("unitVar") || ident.DisplayName.Contains("@"))

    let discardUnitArg (args: Fable.Ident list) =
        match args with
        | [] -> []
        | [ arg ] when isUnitArg arg -> []
        | [ thisArg; arg ] when thisArg.IsThisArgument && isUnitArg arg -> [ thisArg ]
        | args -> args

    let dropUnitCallArg
        (com: Compiler)
        (args: Fable.Expr list)
        (argTypes: Fable.Type list)
        (memberRef: Fable.MemberRef option)
        =
        let parameters =
            match memberRef with
            | Some(Fable.MemberRef(declaringEntity, memberInfo)) ->
                memberRef
                |> Option.bind com.TryGetMember
                |> Option.map (fun memb -> memb.CurriedParameterGroups |> List.concat)
                |> Option.defaultValue []
            | _ -> []

        match args, argTypes, parameters with
        | [ MaybeCasted(Fable.Value(Fable.UnitConstant, _)) ], [ Fable.GenericParam _ ], _ -> args // keep generic unit args
        | [ MaybeCasted(Fable.Value(Fable.UnitConstant, _)) ], [ Fable.Unit ], [ p ] when p.Name.IsSome -> args // keep named unit args
        | [ MaybeCasted(Fable.Value(Fable.UnitConstant, _)) ], _, _ -> []
        | [ Fable.IdentExpr ident ], _, _ when isUnitArg ident -> []
        | _ -> args

    let unboxBoxedArgs (args: Fable.Expr list) =
        args
        |> List.map (
            function
            | Fable.TypeCast(expr, Fable.Any) -> expr // unbox boxed values
            | arg -> arg
        )

    let makeFunctionArgs com ctx (args: FSharpMemberOrFunctionOrValue list) =
        let ctx, args =
            ((ctx, []), args)
            ||> List.fold (fun (ctx, accArgs) var ->
                let newContext, arg = putIdentInScope com ctx var None
                newContext, arg :: accArgs
            )

        ctx, List.rev args

    let bindMemberArgs com ctx (args: FSharpMemberOrFunctionOrValue list list) =
        // The F# compiler "untuples" the args in methods
        let args = List.concat args

        let ctx, thisArg, args =
            match args with
            | firstArg :: restArgs when firstArg.IsMemberThisValue ->
                let ctx, thisArg = putIdentInScope com ctx firstArg None
                let thisArg = { thisArg with IsThisArgument = true }
                let ctx = { ctx with BoundMemberThis = Some thisArg }
                ctx, [ thisArg ], restArgs
            | firstArg :: restArgs when firstArg.IsConstructorThisValue ->
                let ctx, thisArg = putIdentInScope com ctx firstArg None
                let thisArg = { thisArg with IsThisArgument = true }
                let ctx = { ctx with BoundConstructorThis = Some thisArg }
                ctx, [ thisArg ], restArgs
            | _ -> ctx, [], args

        let ctx, args =
            ((ctx, []), args)
            ||> List.fold (fun (ctx, accArgs) arg ->
                let ctx, arg = putIdentInScope com ctx arg None
                ctx, arg :: accArgs
            )

        ctx, thisArg @ (List.rev args)

    let makeTryCatch com ctx r (Transform com ctx body) catchClause finalBody =
        let catchClause =
            match catchClause with
            | Some(PutIdentInScope com ctx (catchContext, catchVar), catchBody) ->
                // Add caughtException to context so it can be retrieved by `reraise`
                let catchContext = { catchContext with CaughtException = Some catchVar }

                Some(catchVar, com.Transform(catchContext, catchBody))
            | None -> None

        let finalizer =
            match finalBody with
            | Some(Transform com ctx finalBody) -> Some finalBody
            | None -> None

        Fable.TryCatch(body, catchClause, finalizer, r)

    /// <summary>Recognizes source factories whose returned computation is native async, including across files.</summary>
    let isNativeAsyncFactory (com: Compiler) (info: Fable.MemberFunctionOrValue) =
        let rec returnsNativeAsync =
            function
            | FSharpExprPatterns.Call(_, memb, _, _, [ _ ]) when
                memb.CompiledName = "Run"
                && (memb.DeclaringEntity
                    |> Option.exists (fun ent -> FsEnt.FullName ent = "Fickl.Core.JsAsyncBuilder"))
                ->
                true
            | FSharpExprPatterns.Let(_, body)
            | FSharpExprPatterns.LetRec(_, body)
            | FSharpExprPatterns.Sequential(_, body)
            | FSharpExprPatterns.Coerce(_, body)
            | FSharpExprPatterns.TypeLambda(_, body)
            | FSharpExprPatterns.TryFinally(body, _, _, _) -> returnsNativeAsync body
            | FSharpExprPatterns.Application(FSharpExprPatterns.Lambda(_, body), _, _) -> returnsNativeAsync body
            | FSharpExprPatterns.IfThenElse(_, first, second) -> returnsNativeAsync first || returnsNativeAsync second
            | FSharpExprPatterns.TryWith(body, _, _, _, handler, _, _) ->
                returnsNativeAsync body || returnsNativeAsync handler
            | _ -> false

        match info with
        | :? FsMemberFunctionOrValue as info ->
            let target = info.FSharpMemberOrFunctionOrValue

            let fileName =
                target.DeclarationLocation.FileName |> Path.normalizePathAndEnsureFsExtension

            if
                com.SourceFiles
                |> Array.exists (fun source -> Path.normalizePathAndEnsureFsExtension source = fileName)
            then
                com.AddWatchDependency fileName

                let rec find declarations =
                    declarations
                    |> List.exists (
                        function
                        | FSharpImplementationFileDeclaration.Entity(_, declarations) -> find declarations
                        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(memb, _, body) when
                            memb.Equals target
                            ->
                            returnsNativeAsync body
                        | _ -> false
                    )

                find (com.GetImplementationFile fileName)
            else
                false
        | _ -> false

    /// Temporary fix for try/with with filtered (typed or `when`) handlers in seq expressions.
    /// FCS compiles the handler of RuntimeHelpers.EnumerateTryWith with FailFilter as the
    /// match-failure action (CheckSequenceExpressions.fs), so the handler's unmatched fallback
    /// branch is emitted as a mistyped `0` (int) where seq<'T> is expected. The branch is
    /// unreachable at runtime (Seq.enumerateTryWith only calls the handler after the filter
    /// matched), but the wrong type breaks statically-typed targets (TypeScript/Dart).
    /// Rewrite the mistyped leaf into a rethrow of the caught exception, which is bottom-typed
    /// on all targets and semantically correct if it were ever reached.
    /// TODO: Remove when FCS compiles the handler with Rethrow like normal try/with does
    /// (see CheckExpressions.fs vs CheckSequenceExpressions.fs).
    /// FCS issue: https://github.com/dotnet/fsharp/issues/20040
    /// Fable PR: https://github.com/fable-compiler/Fable/pull/4719
    let fixEnumerateTryWithHandler (memb: FSharpMemberOrFunctionOrValue) (args: Fable.Expr list) =
        // FullName builds the whole path, and this runs for every call: test the name first
        if
            memb.LogicalName = "EnumerateTryWith"
            && memb.FullName = "Microsoft.FSharp.Core.CompilerServices.RuntimeHelpers.EnumerateTryWith"
        then
            match args with
            | [ source; filterLambda; Fable.Lambda(exIdent, handlerBody, name) ] ->
                let expectedType = handlerBody.Type

                let rec fixLeaf (expr: Fable.Expr) =
                    match expr with
                    | Fable.Value(Fable.NumberConstant _, r) when expr.Type <> expectedType ->
                        makeThrow r expectedType (Fable.IdentExpr exIdent)
                    | Fable.IfThenElse(guardExpr, thenExpr, elseExpr, r) ->
                        Fable.IfThenElse(guardExpr, fixLeaf thenExpr, fixLeaf elseExpr, r)
                    | Fable.DecisionTree(tree, targets) ->
                        let targets = targets |> List.map (fun (idents, e) -> idents, fixLeaf e)

                        Fable.DecisionTree(tree, targets)
                    | Fable.Let(ident, value, body) -> Fable.Let(ident, value, fixLeaf body)
                    | _ -> expr

                [ source; filterLambda; Fable.Lambda(exIdent, fixLeaf handlerBody, name) ]
            | _ -> args
        else
            args

    let addGenArgsToContext (ctx: Context) (memb: FSharpMemberOrFunctionOrValue) (genArgs: Fable.Type list) =
        if not (List.isEmpty genArgs) then
            let genParams =
                match memb.DeclaringEntity with
                // It seems that for F# types memb.GenericParameters contains all generics
                // but for BCL types we need to check the DeclaringEntity generics too
                | Some ent when genArgs.Length > memb.GenericParameters.Count ->
                    Seq.append ent.GenericParameters memb.GenericParameters |> Seq.toList
                | _ -> Seq.toList memb.GenericParameters
                |> List.map genParamName

            if List.sameLength genParams genArgs then
                let ctxGenArgs =
                    (ctx.GenericArgs, List.zip genParams genArgs)
                    ||> List.fold (fun map (k, v) -> Map.add k v map)

                { ctx with GenericArgs = ctxGenArgs }
            else
                ctx
        else
            ctx

    /// Takes only the first CurriedParameterGroup into account.
    /// If there's only a single unit parameter, returns 0.
    let countNonCurriedParams (meth: FSharpMemberOrFunctionOrValue) =
        let args = meth.CurriedParameterGroups

        if args.Count = 0 then
            0
        elif args[0].Count = 1 then
            if isUnit args[0].[0].Type then
                0
            else
                1
        else
            args[0].Count

    /// Same as `countNonCurriedParams` but applied to abstract signatures
    let countNonCurriedParamsForSignature (sign: FSharpAbstractSignature) =
        let args = sign.AbstractArguments

        if args.Count = 0 then
            0
        elif args[0].Count = 1 then
            if isUnit args[0].[0].Type then
                0
            else
                1
        else
            args[0].Count

    // When importing a relative path from a different path where the member,
    // entity... is declared, we need to resolve the path
    let fixImportedRelativePath (com: Compiler) (path: string) sourcePath =
        let file = Path.normalizePathAndEnsureFsExtension sourcePath

        if file = com.CurrentFile then
            path
        else
            Path.Combine(Path.GetDirectoryName(file), path)
            |> Path.getRelativePath com.CurrentFile

    let (|GlobalAtt|ImportAtt|NoGlobalNorImport|) (com: Compiler, atts: Fable.Attribute seq) =
        let (|AttFullName|) (att: Fable.Attribute) = att.Entity.FullName, att

        atts
        |> Seq.tryPick (
            function
            // Disable import of the type decorated by Pojo Attribute unless we are targeting TypeScript
            // See https://github.com/fable-compiler/Fable/issues/4075
            | AttFullName(Atts.pojoDefinedByConsArgs, att) when com.Options.Language <> TypeScript ->
                match att.ConstructorArgs with
                | [ :? string as customName ] -> GlobalAtt(Some customName) |> Some
                | _ -> GlobalAtt(None) |> Some
            | AttFullName(Atts.global_, att) ->
                match att.ConstructorArgs with
                | [ :? string as customName ] -> GlobalAtt(Some customName) |> Some
                | _ -> GlobalAtt(None) |> Some

            | AttFullName(Naming.StartsWith Atts.import _ as fullName, att) ->
                match fullName, att.ConstructorArgs with
                | Atts.importAll, [ (:? string as path) ] -> ImportAtt("*", path.Trim()) |> Some
                | Atts.importDefault, [ (:? string as path) ] -> ImportAtt("default", path.Trim()) |> Some
                | Atts.importMember, [ (:? string as path) ] -> ImportAtt(Naming.placeholder, path.Trim()) |> Some
                | _, [ (:? string as selector); (:? string as path) ] -> ImportAtt(selector.Trim(), path.Trim()) |> Some
                | _ -> None

            | _ -> None
        )
        |> Option.defaultValue NoGlobalNorImport

    /// fickl: the path with the `[<ImportWith>]` attributes, `with { type: "json" }`, on JavaScript and TypeScript
    let withImportAttributes (com: Compiler) (atts: Fable.Attribute seq) (path: string) =
        match com.Options.Language with
        | JavaScript
        | TypeScript ->
            atts
            |> Seq.choose (fun att ->
                match att.Entity.FullName, att.ConstructorArgs with
                | Atts.ficklImportWith, [ (:? string as key); (:? string as value) ] -> Some(key.Trim(), value)
                | _ -> None
            )
            |> Seq.toList
            |> ImportAttributes.encode path
        | _ -> path

    /// Function used to check if calls must be replaced by global idents or direct imports
    let tryGlobalOrImportedMember (com: Compiler) typ (memb: FSharpMemberOrFunctionOrValue) =
        let attributes = memb.Attributes |> Seq.map (fun x -> FsAtt(x) :> Fable.Attribute)

        match com, attributes with
        | GlobalAtt(Some customName) -> makeTypedIdent typ customName |> Fable.IdentExpr |> Some
        | GlobalAtt None -> getMemberDisplayName memb |> makeTypedIdent typ |> Fable.IdentExpr |> Some
        | ImportAtt(selector, path) ->
            let selector =
                if selector = Naming.placeholder then
                    getMemberDisplayName memb
                else
                    selector

            let path =
                match Path.isRelativePath path, memb.DeclaringEntity with
                | true, Some e ->
                    FsEnt.Ref(e).SourcePath
                    |> Option.map (fixImportedRelativePath com path)
                    |> Option.defaultValue path
                | _ -> path

            let path = withImportAttributes com attributes path
            makeImportUserGenerated None typ selector path |> Some
        | _ -> None

    /// Fable.Core's own JS and Python bindings carry no Global attribute and are recognised by namespace.
    /// The namespace alone is not enough: a library may declare its own types in it, e.g. so that
    /// `open Fable.Core.JS` brings them into scope, and those keep the usual semantics.
    let isFableCoreFSharpEntity (ent: FSharpEntity) = ent.Assembly.SimpleName = "Fable.Core"

    let isFableCoreBinding (fullName: string) (ent: FSharpEntity) =
        fullName.StartsWithAny("Fable.Core.JS.", "Fable.Core.Py.")
        && isFableCoreFSharpEntity ent

    let private isFableCoreEntityRef (entRef: Fable.EntityRef) =
        match entRef.Path with
        | Fable.CoreAssemblyName name -> name = "Fable.Core"
        | Fable.AssemblyPath path
        | Fable.PrecompiledLib(_, path) -> System.IO.Path.GetFileNameWithoutExtension(path) = "Fable.Core"
        // Compiling Fable.Core from source, as Fable's own tests do; its files are all named Fable.Core.*.fs
        | Fable.SourcePath path -> System.IO.Path.GetFileName(path).StartsWith("Fable.Core.", StringComparison.Ordinal)

    let tryGlobalOrImportedAttributes (com: Compiler) (entRef: Fable.EntityRef) (attributes: Fable.Attribute seq) =
        let globalRef customName =
            defaultArg customName entRef.DisplayName
            |> makeTypedIdent Fable.Any
            |> Fable.IdentExpr
            |> Some

        match com, attributes with
        | _ when
            entRef.FullName.StartsWith("Fable.Core.JS.", StringComparison.Ordinal)
            && isFableCoreEntityRef entRef
            ->
            globalRef None
        | GlobalAtt customName -> globalRef customName
        | ImportAtt(selector, path) ->
            let selector =
                if selector = Naming.placeholder then
                    entRef.DisplayName
                else
                    selector

            let path =
                if Path.isRelativePath path then
                    entRef.SourcePath
                    |> Option.map (fixImportedRelativePath com path)
                    |> Option.defaultValue path
                else
                    path

            let path = withImportAttributes com attributes path
            makeImportUserGenerated None Fable.Any selector path |> Some
        | _ -> None

    let tryGlobalOrImportedEntity (com: Compiler) (ent: Fable.Entity) =
        tryGlobalOrImportedAttributes com ent.Ref ent.Attributes

    let tryGlobalOrImportedFSharpEntity (com: Compiler) (ent: FSharpEntity) =
        let entRef = FsEnt.Ref ent

        ent.Attributes
        |> Seq.map (fun a -> FsAtt(a) :> Fable.Attribute)
        |> tryGlobalOrImportedAttributes com entRef

    let isErasedOrStringEnumEntity (ent: Fable.Entity) =
        ent.Attributes
        |> Seq.exists (fun att ->
            match att.Entity.FullName with
            | Atts.erase
            | Atts.stringEnum
            | Atts.tsTaggedUnion -> true
            | _ -> false
        )

    let isErasedOrStringEnumFSharpEntity (ent: FSharpEntity) =
        ent.Attributes
        |> Seq.exists (fun att ->
            match (nonAbbreviatedDefinition att.AttributeType).TryFullName with
            | Some(Atts.erase | Atts.stringEnum | Atts.tsTaggedUnion) -> true
            | _ -> false
        )

    let isGlobalOrImportedEntity (ent: Fable.Entity) =
        ent.Attributes
        |> Seq.exists (fun att ->
            match att.Entity.FullName with
            | Atts.global_
            | Naming.StartsWith Atts.import _ -> true
            | _ -> false
        )

    let isGlobalOrImportedFSharpEntity (ent: FSharpEntity) =
        ent.Attributes
        |> Seq.exists (fun att ->
            match (nonAbbreviatedDefinition att.AttributeType).TryFullName with
            | Some(Atts.global_ | Naming.StartsWith Atts.import _) -> true
            | _ -> false
        )

    /// Checks if an attribute is a Python class attribute, either directly via [<Py.ClassAttributes>]
    /// or indirectly via a custom attribute marked with [<Py.ClassAttributesTemplate>].
    let private isPyClassAttribute (att: FSharpAttribute) =
        match att.AttributeType.TryFullName with
        | Some Atts.pyClassAttributes -> true
        | _ ->
            // Check if the attribute type itself has ClassAttributesTemplate
            att.AttributeType.Attributes
            |> Seq.exists (fun a ->
                match a.AttributeType.TryFullName with
                | Some Atts.pyClassAttributesTemplate -> true
                | _ -> false
            )

    /// fickl: the argument of Fickl.Core's [<AttachMembers>] on the entity, true for Fable.Core's or when it has none
    let tryAttachMembersAttribute (ent: FSharpEntity) =
        ent.Attributes
        |> Seq.tryPick (fun att ->
            match att.AttributeType.TryFullName with
            | Some Atts.attachMembers -> Some true
            | Some Atts.ficklAttachMembers ->
                match Seq.tryHead att.ConstructorArguments with
                | Some(_, (:? bool as value)) -> Some value
                | _ -> Some true
            | _ -> None
        )

    /// fickl: the argument of [<Fickl.Core.PrivateFields>] on the entity, true when it has none
    let tryPrivateFieldsAttribute (ent: FSharpEntity) =
        ent.Attributes
        |> Seq.tryPick (fun att ->
            match att.AttributeType.TryFullName with
            | Some Atts.ficklPrivateFields ->
                match Seq.tryHead att.ConstructorArguments with
                | Some(_, (:? bool as value)) -> Some value
                | _ -> Some true
            | _ -> None
        )

    /// fickl: the argument of a [<Fickl.Core.BoundsChecks>] among the attributes
    let tryBoundsChecksAttribute (atts: FSharpAttribute seq) =
        atts
        |> Seq.tryPick (fun att ->
            match att.AttributeType.TryFullName with
            | Some Atts.ficklBoundsChecks ->
                match Seq.tryHead att.ConstructorArguments with
                | Some(_, (:? bool as value)) -> Some value
                | _ -> None
            | _ -> None
        )

    /// fickl: true for a Release build of JavaScript or TypeScript, the only builds where [<BoundsChecks(false)>] applies
    let canUncheckArrays (com: Compiler) =
        not com.Options.DebugMode
        && (com.Options.Language = JavaScript || com.Options.Language = TypeScript)

    /// fickl: the nearest [<Fickl.Core.BoundsChecks>] on the entity or an enclosing one
    let rec private tryEntityBoundsChecks (ent: FSharpEntity) =
        match tryBoundsChecksAttribute ent.Attributes with
        | Some value -> Some value
        | None -> ent.DeclaringEntity |> Option.bind tryEntityBoundsChecks

    /// fickl: whether the code of a file is checked outside any [<Fickl.Core.BoundsChecks>]: false in a source of a
    /// project that sets FicklBoundsChecks to false. Always true outside canUncheckArrays
    let isBoundsCheckedFile (com: Compiler) (file: string) =
        not (canUncheckArrays com) || com.ProjectBoundsChecks file

    /// fickl: false when the nearest [<Fickl.Core.BoundsChecks>] is false, looking at the member, then the declaring
    /// entity and those enclosing it, then the FicklBoundsChecks setting of the project that declares the member.
    /// Always true outside canUncheckArrays
    let isBoundsCheckedMember (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        not (canUncheckArrays com)
        || tryBoundsChecksAttribute memb.Attributes
           |> Option.orElseWith (fun () -> memb.DeclaringEntity |> Option.bind tryEntityBoundsChecks)
           |> Option.defaultWith (fun () -> com.ProjectBoundsChecks memb.DeclarationLocation.FileName)

    /// fickl: isBoundsCheckedMember for the member a call refers to, which may be in another assembly. A member of an
    /// assembly without the attribute is checked
    let isBoundsCheckedCall (com: Compiler) (info: Fable.CallInfo) =
        let tryAttribute (atts: Fable.Attribute seq) =
            atts
            |> Seq.tryPick (fun att ->
                if att.Entity.FullName = Atts.ficklBoundsChecks then
                    match att.ConstructorArgs with
                    | [ (:? bool as value) ] -> Some value
                    | _ -> None
                else
                    None
            )

        let rec ofEntity (entRef: Fable.EntityRef option) =
            match entRef |> Option.bind com.TryGetEntity with
            | Some ent ->
                match tryAttribute ent.Attributes with
                | Some value -> Some value
                | None -> ofEntity ent.DeclaringEntity
            | None -> None

        match info.MemberRef with
        | Some(Fable.MemberRef(entRef, membInfo) as membRef) when canUncheckArrays com ->
            let own =
                if List.contains Atts.ficklBoundsChecks membInfo.AttributeFullNames then
                    com.TryGetMember membRef
                    |> Option.bind (fun memb -> tryAttribute memb.Attributes)
                else
                    None

            match own |> Option.orElseWith (fun () -> ofEntity (Some entRef)) with
            | Some value -> value
            | None -> entRef.SourcePath |> Option.forall com.ProjectBoundsChecks
        | _ -> true

    /// fickl: whether a base class, transitively, is a global, imported or [<AttachMembers>] class
    let rec private inheritsJsClass (ent: FSharpEntity) =
        match ent.BaseType |> Option.bind tryDefinition with
        | Some(baseEnt, _) ->
            isGlobalOrImportedFSharpEntity baseEnt
            || tryAttachMembersAttribute baseEnt = Some true
            || inheritsJsClass baseEnt
        | None -> false

    let isAttachMembersEntity (com: Compiler) (ent: FSharpEntity) =
        not (ent.IsFSharpModule || ent.IsInterface)
        && (
        // com.Options.Language = Php ||
        com.Options.Language = Rust
        || // attach all members for Rust
        (let explicitAttach = tryAttachMembersAttribute ent

         explicitAttach = Some true
         || Seq.exists isPyClassAttribute ent.Attributes
         // fickl: the platform or framework calls the members of a JavaScript subclass on the instance and the class,
         // and #private fields can only be read inside the class body
         || (explicitAttach.IsNone
             && (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
             && ent.IsClass
             && not (isGlobalOrImportedFSharpEntity ent)
             && (inheritsJsClass ent || tryPrivateFieldsAttribute ent = Some true))))

    /// fickl: whether the constructor is an explicit one (`new(...) = ...`) that JavaScript and TypeScript compile to
    /// a function, also in a class that attaches its members. A JS class has a single constructor, which takes the
    /// fields of the class or is its primary constructor, so `new C(...)` cannot run an explicit constructor
    let isExplicitConstructorFunction (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
        && memb.IsConstructor
        && not memb.IsImplicitConstructor

    /// fickl: the [<AttachMembers>] class an optional type extension declared in the class's own file extends,
    /// for JavaScript and TypeScript. Its members compile into the class body like the class's own members.
    /// An extension in another file stays a module function: the class is already emitted there.
    let tryAttachedExtensionEntity (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        if
            memb.IsExtensionMember
            && (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
        then
            memb.ApparentEnclosingEntity
            |> Option.filter (fun ent ->
                isAttachMembersEntity com ent
                && not (isGlobalOrImportedFSharpEntity ent)
                && not (isErasedOrStringEnumFSharpEntity ent)
                && ent.DeclarationLocation.FileName = memb.DeclarationLocation.FileName
            )
        else
            None

    /// fickl: F# compiles an optional extension member as `Type.Member`, and `Type.Member.Static` when static,
    /// this is the name of the member alone
    let extensionMemberName (memb: FSharpMemberOrFunctionOrValue) =
        let name = memb.CompiledName

        if memb.IsExtensionMember then
            let name =
                if not memb.IsInstanceMember && name.EndsWith(".Static", StringComparison.Ordinal) then
                    name.Substring(0, name.Length - ".Static".Length)
                else
                    name

            name.Substring(name.LastIndexOf('.') + 1)
        else
            name

    let isPojoDefinedByConsArgsEntity (entity: Fable.Entity) =
        entity |> hasAttribute Atts.pojoDefinedByConsArgs

    let isPojoDefinedByConsArgsFSharpEntity (ent: FSharpEntity) =
        ent.Attributes |> hasAttrib Atts.pojoDefinedByConsArgs

    let isEmittedOrImportedMember (memb: FSharpMemberOrFunctionOrValue) =
        memb.Attributes
        |> Seq.exists (fun att ->
            match att.AttributeType.TryFullName with
            | Some(Naming.StartsWith Atts.emit _ | Atts.global_ | Naming.StartsWith Atts.import _) -> true
            | _ -> false
        )

    let private isFromDllNotPrecompiled (ent: Fable.EntityRef) =
        match ent.Path with
        | Fable.AssemblyPath _
        | Fable.CoreAssemblyName _ -> true
        | Fable.SourcePath _
        | Fable.PrecompiledLib _ -> false

    let private isReplacementCandidatePrivate isFromDll (entFullName: string) =
        if
            entFullName.StartsWith("System.", StringComparison.Ordinal)
            || entFullName.StartsWith("Microsoft.FSharp.", StringComparison.Ordinal)
        then
            isFromDll ()
        // When compiling Fable itself, Fable.Core entities will be part of the code base, but still need to be replaced
        else
            entFullName = "Fickl.Core.JsInterop"
            || entFullName = "Fickl.Core.JS"
            || entFullName = "Fickl.Core.CancellationExtensions"
            || entFullName = "Fickl.Core.JsEvent"
            || entFullName = "Fickl.Core.Transfer"
            || entFullName = "Fickl.Core.JS.ReadonlyArrayModule"
            || entFullName = "Fickl.Core.JS.ReadonlyArray"
            || entFullName = "Fickl.Core.JS.ProxyHandlerModule"
            || entFullName = "Fickl.Core.KeyOfBuilder"
            || entFullName = "Fickl.Core.KeyOf"
            || entFullName = "Fickl.Core.RecordModule"
            || entFullName = "Fickl.Core.ValueOf"
            || entFullName = "Fickl.Core.Brand"
            || entFullName = "Fickl.Core.I2`2"
            || entFullName = "Fickl.Core.I3`3"
            || entFullName = "Fickl.Core.I4`4"
            || entFullName = "Fickl.Core.Fluent"
            || entFullName = "Fickl.Core.JsAsyncBuilder"
            || entFullName = "Fickl.Core.NativeAsync"
            || entFullName.StartsWith("Fickl.Core.JsGeneratorBuilder", StringComparison.Ordinal)
            || entFullName = "Fickl.Core.NativeGenerators"
            || entFullName = "Fickl.Core.JsGenerator`3"
            || entFullName.StartsWith("Fickl.Core.JsAsyncGeneratorBuilder", StringComparison.Ordinal)
            || entFullName = "Fickl.Core.NativeAsyncGenerators"
            || entFullName = "Fickl.Core.JsAsyncGenerator`3"
            || entFullName.StartsWith("Fickl.Core.TypedArrayExtensions", StringComparison.Ordinal)
            || (entFullName.StartsWith("Fable.Core.", StringComparison.Ordinal)
                && (not (entFullName.StartsWith("Fable.Core.JS.", StringComparison.Ordinal))
                    || entFullName.EndsWith("Attribute", StringComparison.Ordinal)))

    let isReplacementCandidate (ent: Fable.EntityRef) =
        let isFromDll () = isFromDllNotPrecompiled ent
        isReplacementCandidatePrivate isFromDll ent.FullName

    let isReplacementCandidateFrom (ent: FSharpEntity) =
        let isFromDll () = Option.isSome ent.Assembly.FileName
        isReplacementCandidatePrivate isFromDll (FsEnt.FullName ent)

    /// A class Fable compiles to a JS class of its own, which a class it inherits can extend
    let private isCompiledClass (ent: FSharpEntity) =
        ent.IsClass
        && not (
            ent.IsFSharpRecord
            || ent.IsFSharpUnion
            || ent.IsFSharpExceptionDeclaration
            || ent.IsValueType
            || ent.IsInterface
        )
        && ent.TryFullName <> Some Types.object
        && not (isReplacementCandidateFrom ent)
        && not (isGlobalOrImportedFSharpEntity ent)
        && not (isPojoDefinedByConsArgsFSharpEntity ent)

    /// The class of a constructor that JS/TS output would call but never define: `[<Erase>]` drops the class
    /// declaration, so only a constructor bound to native code (Emit, Import, Global) or inlined can be called
    let tryErasedClassOfMissingConstructor (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        match com.Options.Language, memb.DeclaringEntity with
        | (JavaScript | TypeScript), Some ent when
            memb.IsConstructor
            && hasAttrib Atts.erase ent.Attributes
            && isCompiledClass ent
            && not (isEmittedOrImportedMember memb)
            && not (isInline memb)
            ->
            Some ent
        | _ -> None

    let private tryPrimaryConstructor (ent: FSharpEntity) =
        ent.MembersFunctionsAndValues |> Seq.tryFind _.IsImplicitConstructor

    /// A class declared with `val` fields and explicit constructors only, which is compiled with a constructor
    /// that takes its fields
    let private isExplicitClass (ent: FSharpEntity) =
        isCompiledClass ent && Option.isNone (tryPrimaryConstructor ent)

    /// The base type of an explicit class that inherits another explicit class (#87). The class extends it, and its
    /// constructor also takes the base's fields, which an explicit constructor reads from the base object it builds
    let tryExplicitBaseType (ent: Fable.Entity) : Fable.DeclaredType option =
        match ent with
        | :? FsEnt as fsEnt when isExplicitClass fsEnt.FSharpEntity ->
            match tryGetBaseEntity fsEnt.FSharpEntity, ent.BaseType with
            | Some(baseEnt, _), Some baseType when isExplicitClass baseEnt -> Some baseType
            | _ -> None
        | _ -> None

    /// The base type of an explicit class that inherits a class with a primary constructor (#96), with the primary
    /// constructor's parameters. The class extends it, and its constructor also takes those parameters and passes
    /// them to `super`
    let tryPrimaryBaseType (ent: Fable.Entity) : (Fable.DeclaredType * (string * Fable.Type) list) option =
        match ent with
        | :? FsEnt as fsEnt when isExplicitClass fsEnt.FSharpEntity ->
            match tryGetBaseEntity fsEnt.FSharpEntity, ent.BaseType with
            | Some(baseEnt, _), Some baseType when isCompiledClass baseEnt ->
                tryPrimaryConstructor baseEnt
                |> Option.map (fun cons ->
                    let parameters =
                        cons.CurriedParameterGroups
                        |> Seq.concat
                        |> Seq.mapi (fun i p ->
                            let name = p.Name |> Option.defaultValue $"arg%i{i}"
                            name, makeType Map.empty p.Type
                        )
                        |> Seq.toList

                    baseType, parameters
                )
            | _ -> None
        | _ -> None

    /// The base type of an explicit class that inherits a class Fable does not compile, like System.Exception or
    /// an imported class (#334). The class extends it, and an explicit constructor makes the base object it builds
    /// an instance of the class, as the arguments of the base constructor differ between explicit constructors
    let tryForeignBaseType (ent: Fable.Entity) : Fable.DeclaredType option =
        match ent with
        | :? FsEnt as fsEnt when isExplicitClass fsEnt.FSharpEntity ->
            match tryGetBaseEntity fsEnt.FSharpEntity, ent.BaseType with
            | Some(baseEnt, _), Some baseType when not (isCompiledClass baseEnt) -> Some baseType
            | _ -> None
        | _ -> None

    /// Whether the member is the primary constructor of its class
    let isPrimaryConstructor (memb: Fable.MemberFunctionOrValue) =
        match memb with
        | :? FsMemberFunctionOrValue as memb -> memb.FSharpMemberOrFunctionOrValue.IsImplicitConstructor
        | _ -> false

    /// The function a constructor is compiled to, which is declared in the file of its class.
    /// None for a constructor that has no function: one that is inlined or bound to native code
    let tryConstructorFunctionIdent (com: Compiler) (memb: Fable.MemberFunctionOrValue) =
        match memb with
        | :? FsMemberFunctionOrValue as memb ->
            let memb = memb.FSharpMemberOrFunctionOrValue

            if isInline memb || isEmittedOrImportedMember memb then
                None
            else
                getMemberDeclarationName com memb |> fst |> makeIdentExpr |> Some
        | _ -> None

    let getEntityGenParams (ent: Fable.Entity) : (string * Fable.Type) list =
        ent.GenericParameters
        |> List.filter (fun p -> not (p.IsMeasure))
        |> List.map (fun p -> p.Name, Fable.Type.GenericParam(p.Name, p.IsMeasure, Seq.toList p.Constraints))

    let getEntityGenArgs (ent: Fable.Entity) : Fable.Type list = getEntityGenParams ent |> List.map snd

    let getEntityType (ent: Fable.Entity) : Fable.Type =
        let genArgs = getEntityGenArgs ent
        Fable.Type.DeclaredType(ent.Ref, genArgs)

    let getMemberGenParams (memb: Fable.MemberFunctionOrValue) : (string * Fable.Type) list =
        memb.GenericParameters
        |> List.filter (fun p -> not (p.IsMeasure))
        |> List.map (fun p -> p.Name, Fable.Type.GenericParam(p.Name, p.IsMeasure, Seq.toList p.Constraints))

    let getMemberGenArgs (memb: Fable.MemberFunctionOrValue) : Fable.Type list = getMemberGenParams memb |> List.map snd

    let getGenParams (types: Fable.Type list) : (string * Fable.Type) list =
        let rec findGenParams typ =
            match typ with
            | Fable.GenericParam(name, false, _) as t -> [ (name, t) ]
            | t -> t.Generics |> List.collect findGenParams

        types |> List.collect findGenParams |> List.distinctBy fst

    let getGenParamNames (types: Fable.Type list) : string list = getGenParams types |> List.map fst
    let getGenParamTypes (types: Fable.Type list) : Fable.Type list = getGenParams types |> List.map snd

    // fickl: JavaScript and TypeScript pass the base arguments through getExplicitBaseParams in Fable2Babel
    let supportsCompilerGeneratedBaseCall (com: Compiler) =
        match com.Options.Language with
        | Python -> true
        | _ -> false

    // fickl: upstream gates this on supportsCompilerGeneratedBaseCall, which the fork keeps for Python only
    let supportsExplicitConstructorThen (com: Compiler) =
        match com.Options.Language with
        | JavaScript
        | TypeScript
        | Python -> true
        | _ -> false

    /// A class without a primary constructor gets a compiler-generated one that takes its fields
    let hasCompilerGeneratedConstructor (ent: FSharpEntity) =
        ent.IsClass
        && not ent.IsFSharpExceptionDeclaration
        && not ent.IsValueType
        && not (isGlobalOrImportedFSharpEntity ent)
        && (FsEnt.Ref ent).SourcePath.IsSome
        && not (ent.MembersFunctionsAndValues |> Seq.exists _.IsImplicitConstructor)

    /// Base classes with compiler-generated constructors, root first, or None when a base has a primary constructor
    let rec tryGetCompilerGeneratedBases (ent: FSharpEntity) : FSharpEntity list option =
        match tryGetBaseEntity ent with
        | None -> Some []
        | Some(baseEnt, _) when hasCompilerGeneratedConstructor baseEnt ->
            tryGetCompilerGeneratedBases baseEnt
            |> Option.map (fun bases -> bases @ [ baseEnt ])
        | Some _ -> None

    /// Inherited val fields root first, with the base generic arguments resolved through the chain
    let getInheritedValFields (ent: FSharpEntity) (genArgs: Map<string, Fable.Type>) =
        let rec collect (ent: FSharpEntity) genArgs acc =
            match tryGetBaseEntity ent with
            | Some(baseEnt, baseGenArgs) when hasCompilerGeneratedConstructor baseEnt ->
                let baseGenArgs =
                    Seq.zip baseEnt.GenericParameters baseGenArgs
                    |> Seq.map (fun (param, typ) -> genParamName param, makeType genArgs typ)
                    |> Map.ofSeq

                let fields =
                    baseEnt.FSharpFields
                    |> Seq.filter (fun field -> not field.IsStatic)
                    |> Seq.map (fun field -> field, makeType baseGenArgs field.FieldType)
                    |> List.ofSeq

                collect baseEnt baseGenArgs (fields @ acc)
            | _ -> acc

        collect ent genArgs []

    /// We can add a suffix to the entity name for special methods, like reflection declaration
    let entityIdentWithSuffix (com: Compiler) (ent: Fable.EntityRef) suffix =
        let error msg =
            $"%s{msg}: %s{ent.FullName}" |> addErrorAndReturnNull com [] None

        match com.Options.Language, ent.SourcePath with
        | _, None -> error "Cannot reference entity from .dll reference, Fable packages must include F# sources"
        | _, Some file ->
            let entityName = (getEntityDeclarationName com ent) + suffix
            // If precompiling inline function always reference with Import and not as IdentExpr
            if not com.IsPrecompilingInlineFunction && file = com.CurrentFile then
                makeIdentExpr entityName
            else
                com.AddSignatureDependency(file)
                makeInternalClassImport com ent entityName file

    let entityIdent (com: Compiler) (ent: Fable.EntityRef) = entityIdentWithSuffix com ent ""

    /// Compiler-generated constructors of derived classes receive the inherited fields and pass them to the base
    let tryMakeCompilerGeneratedBaseCall (com: Compiler) (ent: FSharpEntity) =
        if supportsCompilerGeneratedBaseCall com && hasCompilerGeneratedConstructor ent then
            match tryGetCompilerGeneratedBases ent with
            | Some(_ :: _ as bases) ->
                let baseEnt = List.last bases

                let args =
                    getInheritedValFields ent Map.empty
                    |> List.map (fun (field, typ) -> makeTypedIdentExpr typ field.Name)

                let baseExpr =
                    match tryGlobalOrImportedFSharpEntity com baseEnt with
                    | Some baseExpr -> baseExpr
                    | None -> FsEnt.Ref baseEnt |> entityIdent com

                Some(Fable.Call(baseExpr, Fable.CallInfo.Create(args = args), Fable.Unit, None))
            | _ -> None
        else
            None

    /// In Python a union is emitted as a public type alias (`type Demo = Demo_A | Demo_B`)
    /// plus a private base class (`_Demo`) that holds the runtime members: attached static
    /// members and the `cases()` method used by reflection. The type alias is typing-only,
    /// so a reference to the union as a runtime value must be redirected to the base class.
    /// Handles the two shapes `entityIdent` produces: a bare identifier for a same-file
    /// union and an internal class import for a union defined in another file. References
    /// to external entities (`[<Import>]`, kind `UserImport`) are left untouched.
    /// See Python/PYTHON-UNION.md.
    let redirectUnionToPythonBaseClass (expr: Fable.Expr) =
        match expr with
        | Fable.IdentExpr ident -> Fable.IdentExpr { ident with Name = "_" + ident.Name }
        | Fable.Import({ Kind = Fable.ClassImport _ } as info, typ, range) ->
            Fable.Import({ info with Selector = "_" + info.Selector }, typ, range)
        | expr -> expr

    /// First checks if the entity is global or imported
    let tryEntityIdentMaybeGlobalOrImported (com: Compiler) (ent: Fable.Entity) =
        match tryGlobalOrImportedEntity com ent with
        | Some _importedEntity as entOpt -> entOpt
        | None ->
            if isFromDllNotPrecompiled ent.Ref then
                None
            else
                Some(entityIdent com ent.Ref)

    let private isInlinedInDeclaringFileOnly (ctx: Context) =
        match ctx.PrecompilingInlineFunction with
        | Some inlineMemb -> not (isNotPrivate inlineMemb)
        | None -> false

    let memberIdent (com: Compiler) (ctx: Context) r typ (memb: FSharpMemberOrFunctionOrValue) membRef =
        let r = r |> Option.map (fun r -> { r with identifierName = Some memb.DisplayName })

        let memberName, hasOverloadSuffix = getMemberDeclarationName com memb

        let memberName =
            match com.Options.Language, memb.DeclaringEntity with
            | Rust, Some ent when not memb.IsInstanceMember || memb.IsExtensionMember ->
                // for Rust, use the namespace for default static interface calls,
                // for other non-instance calls, prefix with the full entity name
                if ent.IsInterface && not memb.IsDispatchSlot && ent.FullName.Contains(".") then
                    let ns, _ = Fable.Naming.splitLastBy "." ent.FullName
                    ns + "." + memberName
                else
                    ent.FullName + "." + memberName
            | _ -> memberName

        let file =
            match memb.DeclaringEntity with
            // Cases when .DeclaringEntity returns None are rare (see #237)
            // We assume the member belongs to the current file
            | None -> Some com.CurrentFile
            | Some ent -> FsEnt.Ref(ent).SourcePath

        match file with
        // A quotation keeps the reference as metadata, so it needs no import
        | None when not ctx.CapturingQuotation ->
            let name =
                match memb.DeclaringEntity with
                | Some ent -> FsEnt.FullName ent + "." + memb.DisplayName
                | None -> memb.DisplayName

            $"Cannot reference member from .dll reference, Fable packages must include F# sources: %s{name}"
            |> addErrorAndReturnNull com [] r
        | file ->
            let file = Option.defaultValue com.CurrentFile file
            // If precompiling inline function always reference with Import and not as IdentExpr
            if not com.IsPrecompilingInlineFunction && file = com.CurrentFile then
                { makeTypedIdent typ memberName with
                    Range = r
                    IsMutable = memb.IsMutable
                }
                |> Fable.IdentExpr
            else
                // If the overload suffix changes, we need to recompile the files that call this member
                if hasOverloadSuffix then
                    com.AddWatchDependency(file)

                com.AddSignatureDependency(file)

                // Private values are not exported so they can't be imported by call sites in other files.
                // We need to handle it manually because Fable handle resolve inline function itself
                if
                    com.IsPrecompilingInlineFunction
                    && not (isNotPrivate memb)
                    && not (isInlinedInDeclaringFileOnly ctx)
                then
                    $"The value '%s{memb.DisplayName}' was marked inline but its implementation makes use of an internal or private function which is not sufficiently accessible"
                    |> addError com [] r

                makeInternalMemberImport com typ membRef memberName file r

    let getFunctionMemberRef (memb: FSharpMemberOrFunctionOrValue) =
        match memb.DeclaringEntity with
        // We cannot retrieve compiler generated members from the entity
        | Some ent when not memb.IsCompilerGenerated ->
            let nonCurriedArgTypes =
                if memb.CurriedParameterGroups.Count = 1 then
                    memb.CurriedParameterGroups[0]
                    |> Seq.mapToList (fun p -> makeType Map.empty p.Type)
                    |> Some
                else
                    None

            let fableMemberFunctionOrValue =
                FsMemberFunctionOrValue(memb) :> Fable.MemberFunctionOrValue

            let attributeFullNames =
                fableMemberFunctionOrValue.Attributes
                |> Seq.map (fun attr -> attr.Entity.FullName)
                |> List.ofSeq

            Fable.MemberRef(
                FsEnt.Ref(ent),
                {
                    CompiledName = memb.CompiledName
                    IsInstance = memb.IsInstanceMember
                    NonCurriedArgTypes = nonCurriedArgTypes
                    AttributeFullNames = attributeFullNames
                }
            )
        | ent ->
            let entRef = ent |> Option.map FsEnt.Ref

            let argTypes =
                memb.CurriedParameterGroups
                |> Seq.concat
                |> Seq.mapToList (fun p -> makeType Map.empty p.Type)

            let returnType = makeType Map.empty memb.ReturnParameter.Type

            Fable.GeneratedMember.Function(
                memb.CompiledName,
                argTypes,
                returnType,
                isInstance = memb.IsInstanceMember,
                hasSpread = hasParamArray memb,
                ?entRef = entRef
            )

    let getValueMemberRef (memb: FSharpMemberOrFunctionOrValue) =
        match memb.DeclaringEntity with
        // We cannot retrieve compiler generated members from the entity
        | Some ent when not memb.IsCompilerGenerated ->
            let fableMemberFunctionOrValue =
                FsMemberFunctionOrValue(memb) :> Fable.MemberFunctionOrValue

            let attributeFullNames =
                fableMemberFunctionOrValue.Attributes
                |> Seq.map (fun attr -> attr.Entity.FullName)
                |> List.ofSeq

            Fable.MemberRef(
                FsEnt.Ref(ent),
                {
                    CompiledName = memb.CompiledName
                    IsInstance = memb.IsInstanceMember
                    NonCurriedArgTypes = None
                    AttributeFullNames = attributeFullNames
                }
            )
        | ent ->
            let entRef = ent |> Option.map FsEnt.Ref
            let typ = makeType Map.empty memb.ReturnParameter.Type

            Fable.GeneratedMember.Value(
                memb.CompiledName,
                typ,
                isInstance = memb.IsInstanceMember,
                isMutable = memb.IsMutable,
                ?entRef = entRef
            )

    let rec tryFindInTypeHierarchy (ent: FSharpEntity) filter =
        if filter ent then
            Some ent
        else
            match tryGetBaseEntity ent with
            | Some(ent, _) -> tryFindInTypeHierarchy ent filter
            | _ -> None

    /// Checks who's the actual implementor of the interface, this entity or any of its parents
    let rec tryFindImplementingEntity (ent: FSharpEntity) interfaceFullName =
        tryFindInTypeHierarchy
            ent
            (fun ent -> ent.DeclaredInterfaces |> Seq.exists (testInterfaceHierarchy interfaceFullName))

    let rec inherits (ent: FSharpEntity) baseFullName =
        tryFindInTypeHierarchy ent (fun ent -> ent.TryFullName = Some baseFullName)
        |> Option.isSome

    let tryMangleAttribute (attributes: FSharpAttribute seq) =
        attributes
        |> tryFindAttrib Atts.mangle
        |> Option.map (fun att ->
            match Seq.tryHead att.ConstructorArguments with
            | Some(_, (:? bool as value)) -> value
            | _ -> true
        )

    let isMangledAbstractEntity (com: Compiler) (ent: FSharpEntity) =
        match ent.TryFullName with
        // By default mangle interfaces in System namespace as they are not meant to interact with JS
        // except those that are used in fable-library Typescript files
        | Some fullName when fullName.StartsWith("System.", StringComparison.Ordinal) ->
            match fullName with
            | Types.object
            | Types.idisposable
            | Types.iasyncdisposable
            | Types.iobservableGeneric
            | Types.iobserverGeneric
            | Types.ienumerableGeneric
            // These are used for injections
            | Types.icomparer
            | Types.icomparerGeneric
            | Types.iequalityComparer
            | Types.iequalityComparerGeneric
            | Types.icomparable
            | Types.icomparableGeneric -> false
            | _ -> true
        // Don't mangle abstract classes in Fable.Core.JS and Fable.Core.Py namespaces
        | Some fullName when isFableCoreBinding fullName ent -> false
        // Don't mangle interfaces by default (for better interop) unless they have Mangle attribute
        | _ when ent.IsInterface -> tryMangleAttribute ent.Attributes |> Option.defaultValue false
        // Mangle members from abstract classes unless they are global/imported or with explicitly attached members
        | _ ->
            not (
                isGlobalOrImportedFSharpEntity ent
                || isAttachMembersEntity com ent
                || isPojoDefinedByConsArgsFSharpEntity ent
            )

    // fickl: isMangledAbstractEntity for a Fable entity, so TypeScript declarations name abstract members
    // as the JavaScript calls them
    /// fickl: the argument of Fickl.Core's [<AttachMembers>] on a Fable entity, true for Fable.Core's or when it has none
    let tryAttachMembersFableAttribute (ent: Fable.Entity) =
        ent.Attributes
        |> Seq.tryPick (fun att ->
            match att.Entity.FullName with
            | Atts.attachMembers -> Some true
            | Atts.ficklAttachMembers ->
                match att.ConstructorArgs with
                | (:? bool as value) :: _ -> Some value
                | _ -> Some true
            | _ -> None
        )

    /// fickl: the argument of [<Fickl.Core.PrivateFields>] on a Fable entity, true when it has none
    let tryPrivateFieldsFableAttribute (ent: Fable.Entity) =
        ent.Attributes
        |> Seq.tryPick (fun att ->
            if att.Entity.FullName = Atts.ficklPrivateFields then
                match att.ConstructorArgs with
                | (:? bool as value) :: _ -> Some value
                | _ -> Some true
            else
                None
        )

    /// fickl: whether a base class of a Fable entity, transitively, is global or imported, or, with
    /// `includeAttached`, has [<AttachMembers>]
    let private inheritsJsFableClass (com: Compiler) includeAttached (ent: Fable.Entity) =
        let rec loop (ent: Fable.Entity) =
            match ent.BaseType |> Option.bind (fun baseType -> com.TryGetEntity baseType.Entity) with
            | Some baseEnt ->
                isGlobalOrImportedEntity baseEnt
                || (includeAttached && tryAttachMembersFableAttribute baseEnt = Some true)
                || loop baseEnt
            | None -> false

        loop ent

    /// fickl: isAttachMembersEntity for a Fable entity, for JavaScript and TypeScript
    let isAttachMembersFableEntity (com: Compiler) (ent: Fable.Entity) =
        match tryAttachMembersFableAttribute ent with
        | Some value -> value
        | None ->
            (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
            && not (ent.IsInterface || ent.IsFSharpModule)
            && not (isGlobalOrImportedEntity ent)
            && (inheritsJsFableClass com true ent
                || tryPrivateFieldsFableAttribute ent = Some true)

    /// fickl: whether the `let` fields of a class compile to ES #private fields: with [<PrivateFields>],
    /// `--privateFields`, or when it inherits a JavaScript class, and only when its members are attached
    let usesPrivateFields (com: Compiler) (ent: Fable.Entity) =
        (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
        && not (
            ent.IsFSharpUnion
            || ent.IsFSharpRecord
            || ent.IsValueType
            || ent.IsFSharpExceptionDeclaration
        )
        && isAttachMembersFableEntity com ent
        && (
            match tryPrivateFieldsFableAttribute ent with
            | Some value -> value
            | None ->
                List.contains Fickl.Options.privateFieldsDefine com.Options.Define
                || inheritsJsFableClass com false ent
        )

    let isMangledAbstractFableEntity (com: Compiler) (ent: Fable.Entity) =
        match ent.FullName with
        | fullName when fullName.StartsWith("System.", StringComparison.Ordinal) ->
            match fullName with
            | Types.object
            | Types.idisposable
            | Types.iasyncdisposable
            | Types.iobservableGeneric
            | Types.iobserverGeneric
            | Types.ienumerableGeneric
            | Types.icomparer
            | Types.icomparerGeneric
            | Types.iequalityComparer
            | Types.iequalityComparerGeneric
            | Types.icomparable
            | Types.icomparableGeneric -> false
            | _ -> true
        | fullName when
            fullName.StartsWithAny("Fable.Core.JS.", "Fable.Core.Py.")
            && isFableCoreEntityRef ent.Ref
            ->
            false
        | _ when ent.IsInterface ->
            ent.Attributes
            |> Seq.tryFind (fun att -> att.Entity.FullName = Atts.mangle)
            |> Option.map (fun att ->
                match att.ConstructorArgs with
                | (:? bool as value) :: _ -> value
                | _ -> true
            )
            |> Option.defaultValue false
        | _ ->
            not (
                isGlobalOrImportedEntity ent
                || isAttachMembersFableEntity com ent
                || isPojoDefinedByConsArgsEntity ent
            )

    let getMangledAbstractMemberName (ent: FSharpEntity) memberName overloadHash =
        // TODO: Error if entity doesn't have fullName?
        let entityName = defaultArg ent.TryFullName ""
        entityName + "." + memberName + overloadHash

    let getAbstractMemberInfo (com: Compiler) (ent: FSharpEntity) (memb: FSharpMemberOrFunctionOrValue) =
        let ent = tryGetInterfaceDefinitionFromMethod memb |> Option.defaultValue ent

        let isSymbol =
            (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
            && ((FsMemberFunctionOrValue.SymbolKeyAttribute memb).IsSome
                || FsMemberFunctionOrValue.HasJsDecorator memb)

        let isMangled = not isSymbol && isMangledAbstractEntity com ent
        let isGetter = FsMemberFunctionOrValue.IsGetter(memb)
        let isSetter = not isGetter && FsMemberFunctionOrValue.IsSetter(memb)

        let name =
            if isMangled then
                let overloadHash =
                    if isGetter || isSetter then
                        ""
                    else
                        getOverloadSuffixFrom ent memb

                getMangledAbstractMemberName ent memb.CompiledName overloadHash
            else if
                // use DisplayName for getters/setters (except for Rust)
                (isGetter || isSetter) && not (com.Options.Language = Rust)
            then
                getMemberDisplayName memb
            else
                extensionMemberName memb

        {|
            name = name
            isMangled = isMangled
            isGetter = isGetter
            isSetter = isSetter
        |}

    // try finding a member's generic parameter that is constrained by an interface
    let tryFindGenParam (ent: FSharpEntity) (membOpt: FSharpMemberOrFunctionOrValue option) =
        membOpt
        |> Option.bind (fun m ->
            m.GenericParameters
            |> Seq.tryFind (fun p ->
                p.Constraints
                |> Seq.exists (fun c ->
                    if c.IsCoercesToConstraint then
                        let t = c.CoercesToTarget

                        if t.HasTypeDefinition then
                            t.TypeDefinition = ent
                        else
                            false
                    else
                        false
                )
            )
        )

    /// <summary>Lowers attached member calls while preserving declaration-bound dispatch for native nonvirtual members.</summary>
    let callAttachedMember
        (com: Compiler)
        (ctx: Context)
        r
        typ
        (callInfo: Fable.CallInfo)
        (entity: FSharpEntity)
        (memb: FSharpMemberOrFunctionOrValue)
        =
        match callInfo.ThisArg with
        | None ->
            // for some reason the callee for generic static interface calls is empty
            // so we have to use the generic param from the enclosing member for that
            let genParamOpt = ctx.EnclosingMember |> tryFindGenParam entity

            match genParamOpt with
            | Some genParam when com.Options.Language = Rust ->
                // let memberName, _ = getMemberDeclarationName com memb
                let memberName = memb.CompiledName // TODO: handle overloads
                let memberName = genParam.FullName + "." + memberName
                let callee = makeIdentExpr memberName
                makeCall r typ callInfo callee
            // Once a function is inlined its generic parameter is resolved: call the concrete type's static member
            | _ when
                (match com.Options.Language with
                 | JavaScript
                 | TypeScript -> true
                 | _ -> false)
                ->
                let implementsInterface (entRef: Fable.EntityRef) =
                    (com.GetEntity entRef).AllInterfaces
                    |> Seq.exists (fun i -> i.Entity.FullName = FsEnt.FullName entity)

                let concrete =
                    match genParamOpt |> Option.bind (fun p -> ctx.GenericArgs.TryFind(genParamName p)) with
                    | Some(Fable.DeclaredType(entRef, _)) -> Some entRef
                    | _ ->
                        // In `'T :> IAdd<'T>` the interface's generic argument is the type the member is called on
                        callInfo.GenericArgs
                        |> List.tryPick (
                            function
                            | Fable.DeclaredType(entRef, _) when implementsInterface entRef -> Some entRef
                            | _ -> None
                        )

                // While an inline function is precompiled, it is the precompiled function that has the parameter
                let genParamOpt =
                    genParamOpt
                    |> Option.orElse (ctx.PrecompilingInlineFunction |> tryFindGenParam entity)

                match concrete, genParamOpt with
                | Some entRef, _ ->
                    let info = getAbstractMemberInfo com entity memb
                    let cons = entityIdent com entRef

                    if info.isGetter then
                        Fable.Get(cons, Fable.FieldInfo.Create(info.name), typ, r)
                    else
                        makeCall r typ callInfo (getField cons info.name)
                // Precompiling an inline function: resolve the call where it is inlined, as a trait call on the type
                | None, Some genParam when ctx.PrecompilingInlineFunction.IsSome ->
                    let sourceType = Fable.GenericParam(genParamName genParam, genParam.IsMeasure, [])

                    Fable.Unresolved(
                        Fable.UnresolvedTraitCall(
                            [ sourceType ],
                            memb.CompiledName,
                            false,
                            callInfo.SignatureArgTypes,
                            callInfo.Args
                        ),
                        typ,
                        r
                    )
                | None, _ ->
                    $"Static abstract member %s{memb.DisplayName} of %s{entity.DisplayName} can only be called where the type is known, e.g. from an inline function: in generic code JavaScript has no type to call it on"
                    |> addErrorAndReturnNull com ctx.InlinePath r
            | _ ->
                // TODO: add support for static interface calls in other languages
                $"Unexpected static interface/override call: %s{memb.FullName}"
                |> attachRange r
                |> failwith

        | Some callee ->
            let preserveDeclaration, isNativeField =
                if
                    (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
                    && memb.IsInstanceMember
                    && not entity.IsInterface
                    && not memb.IsDispatchSlot
                    && not memb.IsOverrideOrExplicitInterfaceImplementation
                    && not (isGlobalOrImportedFSharpEntity entity)
                then
                    let nativeAttributes, _, _, _ = FsMemberFunctionOrValue.JsDecoratorAttributes memb

                    let isNativeField =
                        nativeAttributes
                        |> List.exists (fun att ->
                            att.ConstructorArguments
                            |> Seq.exists (fun (_, value) -> value :? bool && unbox<bool> value)
                        )

                    (not isNativeField
                     && ((FsMemberFunctionOrValue.SymbolKeyAttribute memb).IsSome
                         || not nativeAttributes.IsEmpty)),
                    isNativeField
                else
                    false, false

            let callee =
                match callee with
                | Fable.Value(Fable.BaseValue(Some boundIdent, _), _) when preserveDeclaration || isNativeField ->
                    Fable.IdentExpr boundIdent
                | Fable.Value(Fable.BaseValue(None, typ), range) when preserveDeclaration || isNativeField ->
                    Fable.Value(Fable.ThisValue typ, range)
                | _ when
                    not memb.IsInstanceMember
                    && (FsMemberFunctionOrValue.SymbolKeyAttribute memb).IsSome
                    ->
                    let typ = Fable.DeclaredType(FsEnt.Ref entity, [])

                    match callee with
                    | Fable.IdentExpr ident -> Fable.IdentExpr { ident with Type = typ }
                    | Fable.Import(info, _, range) -> Fable.Import(info, typ, range)
                    | _ -> callee
                | _ -> callee

            let callInfo =
                if preserveDeclaration then
                    { callInfo with
                        ThisArg = Some callee
                        Tags = "native-declaration" :: callInfo.Tags
                    }
                else
                    { callInfo with ThisArg = None }

            let info = getAbstractMemberInfo com entity memb

            if preserveDeclaration then
                let entityGenParamsCount = entity.GenericParameters.Count

                let callInfo =
                    if callInfo.GenericArgs.Length < entityGenParamsCount then
                        callInfo
                    else
                        { callInfo with GenericArgs = List.skip entityGenParamsCount callInfo.GenericArgs }

                makeCall r typ callInfo (entityIdent com (FsEnt.Ref entity))
            elif not info.isMangled && info.isGetter && not (com.Options.Language = Rust) then
                // Set the field as maybe calculated so it's not displaced by beta reduction
                let kind =
                    Fable.FieldInfo.Create(
                        info.name,
                        fieldType = (memb.ReturnParameter.Type |> makeType Map.empty),
                        maybeCalculated = true,
                        ?tag = tryGetFieldTag com memb
                    )

                Fable.Get(callee, kind, typ, r)
            elif not info.isMangled && info.isSetter && not (com.Options.Language = Rust) then
                let membType = memb.CurriedParameterGroups[0].[0].Type |> makeType Map.empty
                let arg = callInfo.Args |> List.tryHead |> Option.defaultWith makeNull
                Fable.Set(callee, Fable.FieldSet(info.name), membType, arg, r)
            else
                let entityGenParamsCount = entity.GenericParameters.Count

                let callInfo =
                    if callInfo.GenericArgs.Length < entityGenParamsCount then
                        callInfo
                    else
                        { callInfo with GenericArgs = List.skip entityGenParamsCount callInfo.GenericArgs }

                getField callee info.name |> makeCall r typ callInfo

    let failReplace (com: IFableCompiler) ctx r (info: Fable.ReplaceCallInfo) (thisArg: Fable.Expr option) =
        let msg =
            if info.DeclaringEntityFullName.StartsWith("Fable.Core.", StringComparison.Ordinal) then
                $"%s{info.DeclaringEntityFullName}.%s{info.CompiledName} is not supported, try updating fable tool"
            else
                com.WarnOnlyOnce(
                    "Fable only supports a subset of standard .NET API, please check https://fable.io/docs/dotnet/compatibility.html. For external libraries, check whether they are Fable-compatible in the package docs."
                )

                let staticSuffix =
                    if Option.isSome thisArg then
                        ""
                    else
                        " (static)"

                $"%s{info.DeclaringEntityFullName}.%s{info.CompiledName}%s{staticSuffix} is not supported by Fable"

        msg |> addErrorAndReturnNull com ctx.InlinePath r

    [<return: Struct>]
    let (|Replaced|_|)
        (com: IFableCompiler)
        (ctx: Context)
        r
        typ
        (callInfo: Fable.CallInfo)
        (memb: FSharpMemberOrFunctionOrValue, entity: FSharpEntity option)
        =
        match entity with
        | Some ent when isReplacementCandidateFrom ent ->
            let info: Fable.ReplaceCallInfo =
                {
                    SignatureArgTypes = callInfo.SignatureArgTypes
                    DeclaringEntityFullName = ent.FullName
                    HasSpread = hasParamArray memb
                    IsModuleValue = isModuleValueForCalls com ent memb
                    IsInterface = ent.IsInterface
                    CompiledName = memb.CompiledName
                    OverloadSuffix =
                        if ent.IsFSharpModule then
                            ""
                        else
                            getOverloadSuffixFrom ent memb
                    GenericArgs = callInfo.GenericArgs
                }

            match ctx.PrecompilingInlineFunction with
            | Some _ ->
                // Deal with reraise so we don't need to save caught exception every time
                match ctx.CaughtException, info.DeclaringEntityFullName, info.CompiledName with
                | Some ex, "Microsoft.FSharp.Core.Operators", "Reraise" when com.Options.Language <> Dart ->
                    makeThrow r typ (Fable.IdentExpr ex) |> ValueSome
                | _ ->
                    // If it's an interface compile the call to the attached member just in case
                    let attachedCall =
                        if info.IsInterface then
                            callAttachedMember com ctx r typ callInfo ent memb |> Some
                        else
                            None

                    let e =
                        Fable.UnresolvedReplaceCall(callInfo.ThisArg, callInfo.Args, info, attachedCall)

                    Fable.Unresolved(e, typ, r) |> ValueSome
            | None ->
                match com.TryReplace(ctx, r, typ, info, callInfo.ThisArg, callInfo.Args) with
                | Some e -> ValueSome e
                | None when info.IsInterface -> callAttachedMember com ctx r typ callInfo ent memb |> ValueSome
                | None -> failReplace com ctx r info callInfo.ThisArg |> ValueSome
        | _ -> ValueNone

    let addWatchDependencyFromMember (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        memb.DeclaringEntity
        |> Option.bind (fun ent -> FsEnt.Ref(ent).SourcePath)
        |> Option.iter com.AddWatchDependency

    [<return: Struct>]
    let (|Emitted|_|)
        (com: Compiler)
        (ctx: Context)
        r
        typ
        (callInfo: Fable.CallInfo option)
        (memb: FSharpMemberOrFunctionOrValue)
        =
        memb.Attributes
        |> Seq.tryPick (fun att ->
            match att.AttributeType.TryFullName with
            | Some(Naming.StartsWith Atts.emit _ as attFullName) ->
                addWatchDependencyFromMember com memb

                let callInfo =
                    match callInfo with
                    | Some i -> i
                    | None -> Fable.CallInfo.Create()
                // Allow combination of Import and Emit attributes
                let callInfo =
                    match tryGlobalOrImportedMember com Fable.Any memb with
                    | Some importExpr -> { callInfo with Fable.ThisArg = Some importExpr }
                    | _ -> callInfo

                let isStatement = tryAttribConsArg att 1 false tryBoolean
                let macro = tryAttribConsArg att 0 "" tryString

                // JS names such as "the-name" need bracket access
                let access name =
                    match com.Options.Language with
                    | JavaScript
                    | TypeScript when Naming.hasIdentForbiddenChars Naming.isJsIdentChar name ->
                        "$0[\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"]"
                    | _ -> "$0." + name

                let macro =
                    match attFullName with
                    | Atts.emitMethod -> access macro + "($1...)"
                    | Atts.emitConstructor -> "new $0($1...)"
                    | Atts.emitIndexer -> "$0[$1]{{=$2}}"
                    | Atts.emitProperty -> access macro + "{{=$1}}"
                    | _ -> macro

                let emitInfo: Fable.EmitInfo =
                    {
                        Macro = macro
                        IsStatement = isStatement
                        CallInfo = callInfo
                    }

                Fable.Emit(emitInfo, typ, r) |> Some
            | _ -> None
        )
        |> ValueOption.ofOption

    [<return: Struct>]
    let (|Imported|_|)
        (com: Compiler)
        (ctx: Context)
        r
        typ
        callInfo
        (memb: FSharpMemberOrFunctionOrValue, entity: FSharpEntity option)
        =
        let importValueType =
            if Option.isSome callInfo then
                Fable.Any
            else
                typ

        match tryGlobalOrImportedMember com importValueType memb, callInfo, entity with
        // Import called as function
        | Some importExpr, Some callInfo, Some e ->
            let isValueOrGetter =
                isModuleValueForCalls com e memb
                || (memb.IsPropertyGetterMethod && (countNonCurriedParams memb) = 0)

            if isValueOrGetter then
                Some importExpr
            else
                makeCall r typ callInfo importExpr |> Some

        // Import called as value
        | Some importExpr, None, _ -> Some importExpr

        // The value/method is not imported, check if the declaring entity is
        | None, Some callInfo, Some e ->
            // fickl: an extension attached to its class is called on the class or the instance, which F# passes
            // as the first argument
            let e, callInfo =
                match tryAttachedExtensionEntity com memb with
                | None -> e, callInfo
                | Some ent ->
                    match callInfo.ThisArg, callInfo.Args with
                    | None, thisArg :: args when memb.IsInstanceMember ->
                        ent,
                        { callInfo with
                            ThisArg = Some thisArg
                            Args = args
                        }
                    | _ -> ent, callInfo

            let moduleOrClassExpr =
                match tryGlobalOrImportedFSharpEntity com e with
                | Some expr -> Some expr
                // AttachMembers/Pojo classes behave
                // the same as global/imported classes — except for inline members,
                // whose declaration is erased from the emitted class. Returning a
                // class expression here would route the call to `callAttachedMember`
                // and emit a property access on a member that does not exist.
                // Skipping it lets the call fall through to the `Inlined` pattern.
                | None when
                    com.Options.Language <> Rust
                    && not (isInline memb)
                    && ((isAttachMembersEntity com e && not (isExplicitConstructorFunction com memb))
                        || isPojoDefinedByConsArgsFSharpEntity e
                        || ((com.Options.Language = JavaScript || com.Options.Language = TypeScript)
                            && ((FsMemberFunctionOrValue.SymbolKeyAttribute memb).IsSome
                                || FsMemberFunctionOrValue.HasJsDecorator memb)))
                    ->
                    let classExpr = FsEnt.Ref e |> entityIdent com

                    // In Python the union type alias carries no members, so attached static
                    // members must be accessed on the private base class.
                    if com.Options.Language = Python && e.IsFSharpUnion then
                        redirectUnionToPythonBaseClass classExpr |> Some
                    else
                        Some classExpr
                | None -> None

            match moduleOrClassExpr, callInfo.ThisArg with
            | Some _, Some _thisArg -> callAttachedMember com ctx r typ callInfo e memb |> Some

            | Some classExpr, None when memb.IsConstructor ->
                let callInfo = { callInfo with Tags = "new" :: callInfo.Tags }
                makeCall r typ callInfo classExpr |> Some

            | Some moduleOrClassExpr, None ->
                if isModuleValueForCalls com e memb then
                    // Set the field as maybe calculated so it's not displaced by beta reduction
                    let kind =
                        Fable.FieldInfo.Create(
                            getMemberDisplayName memb,
                            maybeCalculated = true,
                            ?tag = tryGetFieldTag com memb
                        )

                    Fable.Get(moduleOrClassExpr, kind, typ, r) |> Some
                else
                    let callInfo = { callInfo with ThisArg = Some moduleOrClassExpr }
                    callAttachedMember com ctx r typ callInfo e memb |> Some

            | None, _ -> None
        | _ -> None
        |> Option.tap (fun _ -> addWatchDependencyFromMember com memb)
        |> ValueOption.ofOption

    /// <summary>Expands an inline function. <c>boundsChecked</c> is the [&lt;BoundsChecks>] scope of the inline function,
    /// which its body's replacements follow</summary>
    let inlineExpr (com: IFableCompiler) (ctx: Context) r t callee (info: Fable.CallInfo) membUniqueName boundsChecked =
        let args: Fable.Expr list =
            match callee with
            | Some c -> c :: info.Args
            | None -> info.Args

        let inExpr = com.GetInlineExpr(membUniqueName)
        com.AddWatchDependency(inExpr.FileName)

        let fromFile, fromRange =
            match ctx.InlinePath with
            | {
                  ToFile = file
                  ToRange = r
              } :: _ -> file, r
            | [] -> com.CurrentFile, r

        let genArgs = List.zipSafe inExpr.GenericArgs info.GenericArgs |> Map

        let ctx =
            { ctx with
                GenericArgs = genArgs
                InlinePath =
                    {
                        ToFile = inExpr.FileName
                        ToRange = inExpr.Body.Range
                        FromFile = fromFile
                        FromRange = fromRange
                    }
                    :: ctx.InlinePath
                // fickl: the replacements in the body, resolved here, follow the inline function's [<BoundsChecks>]
                BoundsChecked = boundsChecked
            }

        let bindings, expr = com.ResolveInlineExpr(ctx, inExpr, args)

        match expr with
        // If this is a user import expression, apply the arguments, see #2280
        | Fable.Import(importInfo, ti, r) as importExpr when not importInfo.IsCompilerGenerated ->
            let isGetterOrValue () =
                info.MemberRef
                |> Option.bind com.TryGetMember
                |> Option.map (fun m -> m.IsGetter || m.IsValue)
                |> Option.defaultValue false

            // Check if import has absorbed the arguments, see #2284
            let args =
                let path = importInfo.Path

                match importInfo.Selector, info.Args with
                | sel, (StringConst selArg) :: (StringConst pathArg) :: args when sel = selArg && path = pathArg -> args
                | ("default" | "*"), (StringConst pathArg) :: args when path = pathArg -> args
                | _, args -> args

            // Don't apply args either if this is a class getter, see #2329
            if List.isEmpty args || isGetterOrValue () then
                // Set UserImport(inline=true) to prevent Fable removing args of surrounding function
                Fable.Import({ importInfo with Kind = Fable.UserImport true }, ti, r)
            else
                makeCall r t info importExpr

        | body ->
            // Check the resolved expression has the expected type, see #2644
            let body =
                if t <> body.Type then
                    Fable.TypeCast(body, t)
                else
                    body

            List.fold (fun body (ident, value) -> Fable.Let(ident, value, body)) body bindings

    [<return: Struct>]
    let (|Inlined|_|) (com: IFableCompiler) (ctx: Context) r t callee info (memb: FSharpMemberOrFunctionOrValue) =
        if isInline memb then
            let membUniqueName = getMemberUniqueName memb

            match ctx.PrecompilingInlineFunction with
            | Some memb2 when memb.Equals(memb2) ->
                $"Recursive functions cannot be inlined: (%s{memb.FullName})"
                |> addErrorAndReturnNull com [] r
                |> ValueSome
            | Some _ ->
                let e = Fable.UnresolvedInlineCall(membUniqueName, ctx.Witnesses, callee, info)

                Fable.Unresolved(e, t, r) |> ValueSome
            | None ->
                let boundsChecked = isBoundsCheckedMember com memb
                inlineExpr com ctx r t callee info membUniqueName boundsChecked |> ValueSome
        else
            ValueNone

    /// Member bound to native code (binding) rather than implemented in F#.
    let private callsExternalBinding (memb: FSharpMemberOrFunctionOrValue) =
        isEmittedOrImportedMember memb
        || match memb.DeclaringEntity with
           | Some ent ->
               isGlobalOrImportedFSharpEntity ent
               || isErasedOrStringEnumFSharpEntity ent
               // Fable's own bindings carry no attribute, match by namespace.
               || (
                   match ent.TryFullName with
                   | Some name -> isFableCoreBinding name ent
                   | None -> false
               )
           | None -> false

    /// fickl: `[<PassGenerics>]`, where calls pass the type arguments as trailing hidden arguments (JS/TS)
    module PassGenerics =
        /// Calls of the member pass its type arguments, and its declaration receives them
        let isPassing (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
            match com.Options.Language with
            | JavaScript
            | TypeScript ->
                memb.GenericParameters.Count > 0
                && not (isInline memb)
                && hasAttrib Atts.ficklPassGenerics memb.Attributes
            | _ -> false

        let private isSingleUnit (argTypes: Fable.Type list) =
            match argTypes with
            | [ Fable.Unit ] -> true
            | _ -> false

        /// Why the member cannot receive its type arguments, if it cannot
        let tryGetDeclarationError (memb: FSharpMemberOrFunctionOrValue) =
            if memb.IsDispatchSlot || memb.IsOverrideOrExplicitInterfaceImplementation then
                Some "abstract members, overrides and interface implementations"
            elif hasParamArray memb then
                Some "functions with a ParamArray"
            elif hasAttrib Atts.paramObject memb.Attributes then
                Some "functions with a ParamObject"
            else
                None
            |> Option.map (fun what -> $"PassGenerics is not supported on %s{what}")

        /// The type parameters of the enclosing member that are available at runtime
        let isPassed (com: Compiler) (ctx: Context) (name: string) =
            match ctx.EnclosingMember with
            | Some memb when isPassing com memb -> memb.GenericParameters |> Seq.exists (fun p -> genParamName p = name)
            | _ -> false

        /// A type that is only known at runtime, from the type arguments passed to the enclosing member
        let dependsOnPassed (com: Compiler) (ctx: Context) (typ: Fable.Type) =
            match ctx.EnclosingMember with
            | Some memb when isPassing com memb ->
                let rec dependsOn typ =
                    match typ with
                    | Fable.GenericParam(name = name) -> isPassed com ctx name
                    | typ -> List.exists dependsOn typ.Generics

                dependsOn typ
            | _ -> false

        /// Type info that is not compared at compile time, the type is only known at runtime
        let makeTypeInfo r (typ: Fable.Type) =
            Fable.Value(Fable.TypeInfo(typ, [ "pass-generics" ]), r)

        /// The declared arguments followed by one type info argument per type parameter
        let declarationArgs
            (com: Compiler)
            (ctx: Context)
            (memb: FSharpMemberOrFunctionOrValue)
            (args: Fable.Ident list)
            =
            let thisArg, args = args |> List.partition _.IsThisArgument

            let args =
                if args |> List.map _.Type |> isSingleUnit then
                    []
                else
                    args

            let typeInfos =
                memb.GenericParameters
                |> Seq.map (fun p ->
                    getIdentUniqueName com ctx (genParamName p + "$type")
                    |> makeTypedIdent Fable.MetaType
                )
                |> Seq.toList

            thisArg @ args @ typeInfos

        /// The arguments of a call followed by the type info of each type argument
        let callArgs
            (com: Compiler)
            (ctx: Context)
            r
            (memb: FSharpMemberOrFunctionOrValue)
            (genArgs: Fable.Type list)
            (args: Fable.Expr list)
            =
            if memb.IsDispatchSlot then
                tryGetDeclarationError memb |> Option.iter (addError com ctx.InlinePath r)
                args
            elif List.length genArgs <> memb.GenericParameters.Count then
                $"Cannot pass the type arguments of %s{memb.DisplayName}, they are not known here"
                |> addError com ctx.InlinePath r

                args
            else
                let args =
                    if getArgTypes com memb |> isSingleUnit then
                        []
                    else
                        args

                args
                @ (genArgs
                   |> List.map (fun t -> Fable.Value(Fable.TypeInfo(t, Fable.Tags.empty), r)))

    /// Removes optional arguments set to None in tail position
    let transformOptionalArguments
        (com: IFableCompiler)
        (_ctx: Context)
        (_r: SourceLocation option)
        (memb: FSharpMemberOrFunctionOrValue)
        (args: Fable.Expr list)
        =
        if
            memb.CurriedParameterGroups.Count <> 1
            || memb.CurriedParameterGroups[0].Count <> (List.length args)
            || com.Options.Language = Rust // keep all optional args for Rust
        then
            args
        else
            // Native bindings expect the raw value, not F#'s `Some` wrapper for `?` args.
            let unwrapProvidedOptional = callsExternalBinding memb

            (memb.CurriedParameterGroups[0], args, (true, []))
            |||> Seq.foldBack2 (fun par arg (keepChecking, acc) ->
                if par.IsOptionalArg then
                    match arg with
                    | Fable.Value(Fable.NewOption(None, _, _), _) when keepChecking -> true, acc
                    | Fable.Value(Fable.NewOption(Some value, _, _), _) when unwrapProvidedOptional ->
                        false, value :: acc
                    | _ -> false, arg :: acc
                else
                    false, arg :: acc
            )
            |> snd

    let getInterfaceMembers (com: Compiler) (ent: Fable.Entity) =
        ent.AllInterfaces
        |> Seq.collect (fun ifc ->
            let ifcEnt = com.GetEntity(ifc.Entity)
            ifcEnt.MembersFunctionsAndValues |> Seq.map (fun memb -> ifc, memb)
        )

    let hasInterface fullName (ent: Fable.Entity) =
        ent.AllInterfaces |> Seq.exists (fun ifc -> ifc.Entity.FullName = fullName)

    let hasAttribute fullName (ent: Fable.Entity) =
        ent.Attributes |> Seq.exists (fun att -> att.Entity.FullName = fullName)

    /// fickl: an F# enum with `[<TsEnum>]`, emitted on JavaScript and TypeScript as an object of its members
    let isTsEnumEntity (com: Compiler) (ent: Fable.Entity) =
        (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
        && ent.IsEnum
        && hasAttribute Atts.ficklTsEnum ent

    let hasStructuralEquality (ent: Fable.Entity) =
        (ent |> hasAttribute Atts.structuralEquality)
        || not (ent |> hasAttribute Atts.noEquality)
           && not (ent |> hasAttribute Atts.referenceEquality)
           && (ent.IsFSharpRecord
               || ent.IsFSharpUnion
               || ent.IsValueType
               || (ent |> hasInterface Types.iStructuralEquatable))

    let hasStructuralComparison (ent: Fable.Entity) =
        (ent |> hasAttribute Atts.structuralComparison)
        || not (ent |> hasAttribute Atts.noComparison)
           && (ent.IsFSharpRecord
               || ent.IsFSharpUnion
               || ent.IsValueType
               || (ent |> hasInterface Types.iStructuralComparable))

    let isCallableInterface (entity: FSharpEntity) =
        entity.Attributes
        |> Seq.exists (fun attribute -> attribute.AttributeType.TryFullName = Some Atts.callableInterface)

    /// fickl: the Invoke method of a callable interface, which compiles to the function itself
    let isCallableInvoke (memb: FSharpMemberOrFunctionOrValue) =
        memb.CompiledName = "Invoke" && not memb.IsProperty

    let rec validateCallableInterface (com: IFableCompiler) (entity: FSharpEntity) =
        let members =
            entity.MembersFunctionsAndValues |> Seq.filter _.IsInstanceMember |> Seq.toList

        // fickl: members other than Invoke are properties and methods of the function object
        let invokes = members |> List.filter isCallableInvoke

        let inheritanceError =
            Some
                "CallableInterface inheritance requires a single callable base; an inheriting interface can add properties and methods, but not Invoke"

        if com.Options.Language <> JavaScript && com.Options.Language <> TypeScript then
            Some "CallableInterface is only supported for JavaScript and TypeScript"
        elif not entity.IsInterface then
            Some "CallableInterface requires an interface"
        elif entity.DeclaredInterfaces.Count <> 0 then
            let parentsAreCallable =
                entity.DeclaredInterfaces
                |> Seq.forall (fun parent ->
                    match tryDefinition parent with
                    | Some(parentEntity, _) when isCallableInterface parentEntity ->
                        (validateCallableInterface com parentEntity).IsNone
                    | _ -> false
                )

            // A diamond is one implementation slot only when every path reaches the
            // same instantiated declaring interface, not merely an equivalent signature.
            let slots =
                entity.AllInterfaces
                |> Seq.filter (fun parent ->
                    match tryDefinition parent with
                    | Some(parentEntity, _) ->
                        parentEntity.MembersFunctionsAndValues
                        |> Seq.exists (fun memb -> memb.IsInstanceMember && isCallableInvoke memb)
                    | _ -> false
                )
                |> Seq.distinct
                |> Seq.length

            if invokes.IsEmpty && parentsAreCallable && slots = 1 then
                None
            else
                inheritanceError
        else
            match invokes with
            | [ memberInfo ] when memberInfo.CurriedParameterGroups.Count = 1 -> None
            | _ -> Some "CallableInterface requires exactly one instance Invoke method with one argument group"

    let makeCallWithArgInfo
        com
        (ctx: Context)
        r
        typ
        callee
        (memb: FSharpMemberOrFunctionOrValue)
        membRef
        (callInfo: Fable.CallInfo)
        =
        match memb, memb.DeclaringEntity with
        // Inside a quotation, keep the original member call as-is (skip replace/emit/import/inline)
        // so QuotationEmitter gets the real .NET metadata. Tag plain property getters so
        // QuotationEmitter can represent them as PropertyGet instead of a method Call.
        | _ when ctx.CapturingQuotation ->
            let membTyp = makeType ctx.GenericArgs memb.FullType

            let callInfo =
                if memb.IsPropertyGetterMethod && countNonCurriedParams memb = 0 then
                    { callInfo with Tags = "property" :: callInfo.Tags }
                else
                    callInfo

            memberIdent com ctx r membTyp memb membRef |> makeCall r typ callInfo

        | Emitted com ctx r typ (Some callInfo) emitted, _ -> emitted
        | Imported com ctx r typ (Some callInfo) imported -> imported
        | Replaced com ctx r typ callInfo replaced -> replaced
        | Inlined com ctx r typ callee callInfo expr, _ -> expr

        | Try (tryGetIdentFromScope ctx r None) funcExpr, Some entity ->
            if isModuleValueForCalls com entity memb then
                funcExpr
            else
                makeCall r typ callInfo funcExpr

        | _, Some entity when entity.IsDelegate ->
            match callInfo.ThisArg, memb.DisplayName with
            | Some callee, "Invoke" ->
                // fickl: the generic arguments belong to the delegate type, not to the function it holds
                let callInfo =
                    { callInfo with
                        ThisArg = None
                        GenericArgs = []
                    }

                makeCall r typ callInfo callee
            | _ ->
                "Only Invoke is supported in delegates"
                |> addErrorAndReturnNull com ctx.InlinePath r

        | _, Some entity when memb.IsInstanceMember && isCallableInterface entity && isCallableInvoke memb ->
            match validateCallableInterface com entity, callInfo.ThisArg with
            | None, Some callee ->
                let callInfo =
                    { callInfo with
                        ThisArg = None
                        GenericArgs = List.skip entity.GenericParameters.Count callInfo.GenericArgs
                    }

                makeCall r typ callInfo callee
            | Some error, _ -> error |> addErrorAndReturnNull com ctx.InlinePath r
            | None, None ->
                "Only Invoke is supported on callable interfaces"
                |> addErrorAndReturnNull com ctx.InlinePath r

        | _, Some entity when
            memb.IsInstanceMember
            && isCallableInterface entity
            && (validateCallableInterface com entity).IsSome
            ->
            (validateCallableInterface com entity).Value
            |> addErrorAndReturnNull com ctx.InlinePath r

        // Check if this is an interface or abstract/overriden method
        | _, Some entity when
            entity.IsInterface && memb.IsInstanceMember
            || memb.IsOverrideOrExplicitInterfaceImplementation
            || memb.IsDispatchSlot
            ->

            // When calling `super` in an override, it may happen the method is not originally declared
            // by the immediate parent, so we need to go through the hierarchy until we find the original declaration
            // (this is important to get the correct mangled name)
            let entity, memb =
                match memb.IsOverrideOrExplicitInterfaceImplementation, callInfo.ThisArg with
                | true, Some(Fable.Value(Fable.BaseValue _, _)) ->
                    // Only compare param types for overloads (single curried parameter group)
                    let paramTypes =
                        if memb.CurriedParameterGroups.Count = 1 then
                            memb.CurriedParameterGroups[0]
                            |> Seq.map (fun p -> makeType Map.empty p.Type)
                            |> Seq.toArray
                            |> Some
                        else
                            None

                    let baseEntity =
                        entity
                        |> tryFindBaseEntity (fun ent ->
                            tryFindAbstractMember com ent memb.CompiledName memb.IsInstanceMember paramTypes
                            |> Option.isSome
                        )
                        |> Option.defaultValue entity

                    // Also find the member from the base entity so the overload hash is computed
                    // with matching generic parameter names. When 'memb' is an override from a
                    // subclass with different generic param names than the base entity, the hash
                    // would be wrong if we use the override member with the base entity. (#3895)
                    let baseMember =
                        tryFindAbstractMember com baseEntity memb.CompiledName memb.IsInstanceMember paramTypes
                        |> Option.defaultValue memb

                    baseEntity, baseMember
                | _ -> entity, memb

            callAttachedMember com ctx r typ callInfo entity memb

        | _, Some entity when isModuleValueForCalls com entity memb ->
            let typ = makeType ctx.GenericArgs memb.FullType
            memberIdent com ctx r typ memb membRef

        // (optional, Dart only) Call the implicit constructor instead of the mangled one
        | _, Some entity when com.Options.Language = Dart && memb.IsImplicitConstructor ->
            let classExpr = FsEnt.Ref entity |> entityIdent com
            let callInfo = { callInfo with Tags = "new" :: callInfo.Tags }
            makeCall r typ callInfo classExpr
        | _ ->
            // If member looks like a value but behaves like a function (has generic args) the type from F# AST is wrong (#2045).
            let typ = makeType ctx.GenericArgs memb.FullType
            let retTyp = makeType ctx.GenericArgs memb.ReturnParameter.Type
            let callInfo = { callInfo with Tags = "value" :: callInfo.Tags }
            let callExpr = memberIdent com ctx r typ memb membRef |> makeCall r retTyp callInfo

            let fableMember = FsMemberFunctionOrValue(memb)
            // TODO: Move plugin application to FableTransforms
            com.ApplyMemberCallPlugin(fableMember, callExpr)

    /// fickl: a `System.Array` member called on a `'T[,]`. The Fable type of a `'T[,]` is that of a jagged array,
    /// where `Length` is the number of rows, so only the F# type of the callee tells the two apart.
    let isMultiDimArrayMember (com: IFableCompiler) (fsCallee: FSharpExpr) (memb: FSharpMemberOrFunctionOrValue) =
        match com.Options.Language, memb.DeclaringEntity, fsCallee.Type with
        | (JavaScript | TypeScript), Some ent, NonAbbreviatedType calleeType ->
            calleeType.HasTypeDefinition
            && calleeType.TypeDefinition.IsArrayType
            && calleeType.TypeDefinition.ArrayRank > 1
            && FsEnt.FullName ent = Types.array
        | _ -> false

    /// Replaces the member as one of `System.Array` followed by the rank, as in "System.Array`2"
    let makeMultiDimArrayMemberCall
        (com: IFableCompiler)
        (ctx: Context)
        r
        typ
        (NonAbbreviatedType calleeType: FSharpType)
        (callee: Fable.Expr)
        (args: Fable.Expr list)
        (memb: FSharpMemberOrFunctionOrValue)
        =
        let info: Fable.ReplaceCallInfo =
            {
                SignatureArgTypes = getArgTypes com memb
                DeclaringEntityFullName = FsEnt.FullName calleeType.TypeDefinition
                HasSpread = false
                IsModuleValue = false
                IsInterface = false
                CompiledName = memb.CompiledName
                OverloadSuffix = ""
                GenericArgs = []
            }

        match com.TryReplace(ctx, r, typ, info, Some callee, args) with
        | Some e -> e
        | None -> failReplace com ctx r info (Some callee)

    let makeCallFrom
        (com: IFableCompiler)
        (ctx: Context)
        r
        typ
        (genArgs: Fable.Type list)
        callee
        args
        (memb: FSharpMemberOrFunctionOrValue)
        =
        let ctx = addGenArgsToContext ctx memb genArgs
        let memberRef = getFunctionMemberRef memb

        let makeCall typ callee args =
            Fable.CallInfo.Create(
                ?thisArg = callee,
                args =
                    (if PassGenerics.isPassing com memb then
                         // Trailing optional arguments are kept, the type arguments come after them
                         PassGenerics.callArgs com ctx r memb genArgs args
                     else
                         transformOptionalArguments com ctx r memb args),
                genArgs = genArgs,
                sigArgTypes = getArgTypes com memb,
                // isCons = memb.IsConstructor,
                memberRef = memberRef
            )
            |> makeCallWithArgInfo com ctx r typ callee memb memberRef

        match
            TaggedTemplates.tryTransformCall com ctx r typ memb callee args,
            (TypeGuards.tryGet com memb: TypeGuards.TypeGuard option)
        with
        | Some tagged, _ -> tagged
        | None, Some guard when guard.Return <> TypeGuards.GuardReturn.Direct && not ctx.CapturingQuotation ->
            let paramCount = memb.CurriedParameterGroups |> Seq.sumBy _.Count

            match TypeGuards.bindArguments com ctx guard callee args paramCount with
            | callee, args, Some guarded, bindings ->
                let call = makeCall (TypeGuards.compiledReturnType guard typ) callee args

                (bindings, TypeGuards.transformCall com r guard typ call guarded)
                ||> List.foldBack (fun (ident, value) body -> Fable.Let(ident, value, body))
            | _ -> makeCall typ callee args
        | _ -> makeCall typ callee args

    let makeValueFrom (com: IFableCompiler) (ctx: Context) r (v: FSharpMemberOrFunctionOrValue) =
        let typ = makeType ctx.GenericArgs v.FullType

        match v, v.DeclaringEntity with
        | _ when typ = Fable.Unit && v.IsCompilerGenerated ->
            // if com.Options.Verbosity = Verbosity.Verbose && not v.IsCompilerGenerated then // See #1516
            //     $"Value %s{v.DisplayName} is replaced with unit constant"
            //     |> addWarning com ctx.InlinePath r
            Fable.Value(Fable.UnitConstant, r)
        | Emitted com ctx r typ None emitted, _ -> emitted
        | Imported com ctx r typ None imported -> imported
        | Try (tryGetIdentFromScope ctx r (Some typ)) expr, _ -> expr
        | _ -> getValueMemberRef v |> memberIdent com ctx r typ v

    /// Suffix of the function that builds the custom attributes of a union's cases (JS/TS)
    let caseAttributesSuffix = "_$caseAttributes"

    /// Whether the attribute class is compiled by Fable, so an instance of it can be built at runtime
    let isConstructibleAttribute (com: Compiler) (att: Fable.Attribute) =
        let fullName = att.Entity.FullName

        att.Entity.SourcePath.IsSome
        && not (fullName.StartsWith("Fable.Core.", StringComparison.Ordinal))
        && not (fullName.StartsWith("Fickl.Core.", StringComparison.Ordinal))
        && com.TryGetEntity(att.Entity)
           |> Option.exists (fun ent ->
               List.isEmpty ent.GenericParameters
               && not (isErasedOrStringEnumEntity ent)
               && not (isGlobalOrImportedEntity ent)
           )

    /// Whether the union gets a function building the custom attributes of its cases (JS/TS)
    let hasConstructibleCaseAttributes (com: Compiler) (ent: Fable.Entity) =
        (com.Options.Language = JavaScript || com.Options.Language = TypeScript)
        && not com.Options.NoReflection
        && ent.IsFSharpUnion
        && not (isErasedOrStringEnumEntity ent)
        && not (isGlobalOrImportedEntity ent)
        && ent.UnionCases
           |> List.exists (fun uci -> uci.Attributes |> Seq.exists (isConstructibleAttribute com))

    let rec private tryMakeAttributeArg (typ: Fable.Type) (value: obj) : Fable.Expr option =
        let all (exprs: Fable.Expr option list) =
            if List.forall Option.isSome exprs then
                Some(List.choose id exprs)
            else
                None

        match value with
        | null -> makeNullTyped typ |> Some
        | :? FSharpType as t -> makeType Map.empty t |> makeTypeInfo None |> Some
        | :? (obj[]) as values ->
            let elementType =
                match typ with
                | Fable.Array(elementType, _) -> elementType
                | _ -> Fable.Any

            values
            |> Array.toList
            |> List.map (tryMakeAttributeArg elementType)
            |> all
            |> Option.map (makeArray elementType)
        | value ->
            try
                match typ with
                | Fable.Boolean
                | Fable.String
                | Fable.Char
                | Fable.Number _ -> makeTypeConst None typ value |> Some
                | _ -> makeConstFromObj value |> Some
            with _ ->
                None

    let rec private tryFindAttributeSetter (ent: FSharpEntity) (name: string) =
        if (FsEnt.Ref ent).SourcePath.IsNone then
            None
        else
            ent.TryGetMembersFunctionsAndValues()
            |> Seq.tryPick (fun memb ->
                if not memb.IsInstanceMember then
                    None
                elif memb.IsPropertySetterMethod && memb.CompiledName = "set_" + name then
                    Some memb
                elif memb.IsProperty && memb.HasSetterMethod && memb.DisplayName = name then
                    Some memb.SetterMethod
                else
                    None
            )
            |> Option.orElseWith (fun () ->
                tryGetBaseEntity ent
                |> Option.bind (fun (baseEnt, _) -> tryFindAttributeSetter baseEnt name)
            )

    /// The expression building the attribute: the call of the constructor the attribute names,
    /// followed by the setters of its named arguments
    let private tryMakeAttributeInstance (com: IFableCompiler) (ctx: Context) identName (att: FSharpAttribute) =
        let attEnt = nonAbbreviatedDefinition att.AttributeType
        let typ = Fable.DeclaredType(FsEnt.Ref attEnt, [])
        let consArgs = att.ConstructorArguments |> Seq.toList

        let cons =
            attEnt.TryGetMembersFunctionsAndValues()
            |> Seq.tryFind (fun memb ->
                let parameters = memb.CurriedParameterGroups |> Seq.concat |> Seq.toList

                memb.IsConstructor
                && parameters.Length = consArgs.Length
                && List.forall2
                    (fun (p: FSharpParameter) (argType, _) -> makeType Map.empty p.Type = makeType Map.empty argType)
                    parameters
                    consArgs
            )

        let makeArgs args =
            let args =
                args
                |> List.map (fun (argType, value) -> tryMakeAttributeArg (makeType Map.empty argType) value)

            if List.forall Option.isSome args then
                Some(List.choose id args)
            else
                None

        let setters =
            att.NamedArguments
            |> Seq.toList
            // A named argument that sets a field finds no setter
            |> List.map (fun (argType, name, _, value) ->
                match tryFindAttributeSetter attEnt name, makeArgs [ argType, value ] with
                | Some setter, Some args -> Some(setter, args)
                | _ -> None
            )

        match cons, makeArgs consArgs with
        | Some cons, Some args when List.forall Option.isSome setters ->
            let instance = makeCallFrom com ctx None typ [] None args cons

            match List.choose id setters with
            | [] -> Some instance
            | setters ->
                let ident = makeTypedIdent typ identName
                let identExpr = Fable.IdentExpr ident

                let body =
                    [
                        for setter, args in setters do
                            makeCallFrom com ctx None Fable.Unit [] (Some identExpr) args setter
                        identExpr
                    ]
                    |> Fable.Sequential

                Some(Fable.Let(ident, instance, body))
        | _ -> None

    /// The custom attributes of each union case, as an array of arrays indexed by the case tag,
    /// together with the names of the identifiers it declares
    let makeCaseAttributes (com: IFableCompiler) (ctx: Context) (ent: FSharpEntity) =
        let usedNames = HashSet<string>()

        let cases =
            ent.UnionCases
            |> Seq.toList
            |> List.mapi (fun tag uci ->
                uci.Attributes
                |> Seq.toList
                |> List.filter (fun att -> isConstructibleAttribute com (FsAtt att))
                |> List.mapi (fun index att ->
                    let identName = $"att%i{tag}_%i{index}"

                    match tryMakeAttributeInstance com ctx identName att with
                    | Some(Fable.Let _ as expr) ->
                        usedNames.Add(identName) |> ignore
                        Some expr
                    | Some expr -> Some expr
                    | None ->
                        $"Cannot build %s{att.AttributeType.DisplayName} for union case %s{uci.Name}: only constructors and property setters declared in F# source, with constant arguments, are supported. UnionCaseInfo.GetCustomAttributes will not return it."
                        |> addWarning com ctx.InlinePath (Some(makeRange uci.DeclarationLocation))

                        None
                )
                |> List.choose id
            )
            // The runtime reads a missing entry as no attributes
            |> List.rev
            |> List.skipWhile List.isEmpty
            |> List.rev
            |> List.map (makeArray Fable.Any)

        makeArray (Fable.Array(Fable.Any, Fable.MutableArray)) cases, Set.ofSeq usedNames

    /// Runtime checks that tell apart union cases the tag or type test alone cannot
    [<RequireQualifiedAccess>]
    type DerivedCaseTest =
        | HasField of name: string
        | LacksField of name: string
        | FieldOfType of name: string * typ: Fable.Type
        | NotOfType of typ: Fable.Type
        | NotCaseTest of macro: string
        | NotCaseTestOfType of typ: Fable.Type * macro: string

    let private tryTaggedUnionTagKey (rule: CaseRules) (unionCase: FSharpUnionCase) =
        match transformStringEnum rule unionCase with
        | Fable.Value(Fable.StringConstant s, _) -> Some("s:" + s)
        | Fable.Value(Fable.BoolConstant b, _) -> Some("b:" + string b)
        | Fable.Value(Fable.NumberConstant(v, _), _) -> Some("n:" + string v)
        | _ -> None

    let taggedUnionTagDisplay (rule: CaseRules) (unionCase: FSharpUnionCase) =
        match FsUnionCase.CompiledValue unionCase with
        | Some(CompiledValue.Integer i) -> string i
        | Some(CompiledValue.Float f) -> string f
        | Some(CompiledValue.Boolean b) -> (string b).ToLowerInvariant()
        | None ->
            match transformStringEnum rule unionCase with
            | Fable.Value(Fable.StringConstant s, _) -> $"\"%s{s}\""
            | _ -> "the same tag"

    type private TaggedUnionField =
        {
            Name: string
            Type: Fable.Type
            Display: string
        }

    /// Keep in sync with Fable2Babel.Reflection.transformTypeTest: equal keys are the same runtime test, None is untestable
    let rec private tryRuntimeTypeTestKey (com: Compiler) (typ: Fable.Type) : string option =
        match typ with
        | Fable.String
        | Fable.Char -> Some "string"
        | Fable.Boolean -> Some "boolean"
        | Fable.Number(Decimal, _) -> Some "decimal"
        | Fable.Number((Int64 | UInt64 | Int128 | UInt128 | BigInt | NativeInt | UNativeInt), _) -> Some "bigint"
        | Fable.Number _ -> Some "number"
        | Fable.Regex -> Some "regexp"
        | Fable.LambdaType _
        | Fable.DelegateType _ -> Some "function"
        | Fable.Array _
        | Fable.Tuple _ -> Some "array"
        | Fable.List _ -> Some "list"
        | Fable.Nullable(genArg, _) -> tryRuntimeTypeTestKey com genArg
        | Fable.DeclaredType(entRef, _) ->
            match com.TryGetEntity entRef with
            | None -> None
            | Some _ when isReplacementCandidate entRef -> None
            | Some ent when hasAttribute Atts.stringEnum ent -> Some "string"
            | Some ent when hasAttribute Atts.erase ent && ent.IsFSharpUnion ->
                match ent.UnionCases with
                | [ uci ] when List.isSingle uci.UnionCaseFields ->
                    tryRuntimeTypeTestKey com uci.UnionCaseFields[0].FieldType
                | cases when cases |> List.forall (fun c -> List.isEmpty c.UnionCaseFields) -> Some "string"
                | _ -> None
            | Some ent when
                ent.IsMeasure
                || isErasedOrStringEnumEntity ent
                || isPojoDefinedByConsArgsEntity ent
                ->
                None
            | Some ent when ent.IsInterface && not (isGlobalOrImportedEntity ent) -> None
            | Some ent -> Some("instanceof:" + ent.FullName)
        | _ -> None

    let rec private isSubtypeOf (com: Compiler) (baseFullName: string) (entRef: Fable.EntityRef) =
        entRef.FullName = baseFullName
        || match com.TryGetEntity entRef with
           | None -> false
           | Some ent ->
               ent.AllInterfaces |> Seq.exists (fun ifc -> ifc.Entity.FullName = baseFullName)
               || (
                   match ent.BaseType with
                   | Some baseType -> isSubtypeOf com baseFullName baseType.Entity
                   | None -> false
               )

    /// Whether every value of `sub` also passes the runtime test of `super`
    let private passesTestOf (com: Compiler) (super: Fable.Type) (sub: Fable.Type) =
        match super, sub with
        | Fable.DeclaredType(superRef, _), Fable.DeclaredType(subRef, _) -> isSubtypeOf com superRef.FullName subRef
        | _ -> false

    /// A required field that only one side has
    let private tryDistinguishByPresence (mine: TaggedUnionField list) (other: TaggedUnionField list) =
        let isRequired (f: TaggedUnionField) =
            match f.Type with
            | Fable.Option _ -> false
            | _ -> true

        let hasName name (fields: TaggedUnionField list) =
            fields |> List.exists (fun f -> f.Name = name)

        let byPresence =
            mine
            |> List.tryFind (fun f -> isRequired f && not (hasName f.Name other))
            |> Option.map (fun f -> DerivedCaseTest.HasField f.Name)

        let byAbsence () =
            other
            |> List.tryFind (fun f -> isRequired f && not (hasName f.Name mine))
            |> Option.map (fun f -> DerivedCaseTest.LacksField f.Name)

        byPresence |> Option.orElseWith byAbsence

    let private tryDistinguishTaggedUnionCase
        (com: Compiler)
        (mine: TaggedUnionField list)
        (other: TaggedUnionField list)
        =
        let byType () =
            mine
            |> List.tryPick (fun f ->
                match List.tryFind (fun (o: TaggedUnionField) -> o.Name = f.Name) other with
                | None -> None
                | Some o ->
                    match tryRuntimeTypeTestKey com f.Type, tryRuntimeTypeTestKey com o.Type with
                    | Some myKey, Some otherKey when
                        myKey <> otherKey
                        && not (passesTestOf com f.Type o.Type)
                        && not (passesTestOf com o.Type f.Type)
                        ->
                        Some(DerivedCaseTest.FieldOfType(f.Name, f.Type))
                    | _ -> None
            )

        tryDistinguishByPresence mine other |> Option.orElseWith byType

    /// Why a type is known to have no runtime test, None when it has one or when this is unknown
    let private tryUntestableKind (com: Compiler) (typ: Fable.Type) =
        match typ with
        | Fable.Any -> Some "which can hold any value"
        | Fable.GenericParam _ -> Some "a generic parameter unknown at runtime"
        | Fable.DeclaredType(entRef, _) when (tryRuntimeTypeTestKey com typ).IsNone ->
            match com.TryGetEntity entRef with
            | Some ent when isPojoDefinedByConsArgsEntity ent -> Some "a Pojo that is a plain object at runtime"
            | Some ent when ent.IsInterface -> Some "an interface that does not exist at runtime"
            | Some ent when isErasedOrStringEnumEntity ent -> Some "an erased type"
            | _ -> None
        | _ -> None

    let isUntestableType (com: Compiler) (typ: Fable.Type) = (tryUntestableKind com typ).IsSome

    let private describeUntestableType (com: Compiler) (f: TaggedUnionField) =
        let kind =
            tryUntestableKind com f.Type
            |> Option.defaultValue "a type that cannot be tested at runtime"

        $"field '%s{f.Name}' has type '%s{f.Display}', %s{kind}"

    /// Why no field of `mine` tells it apart from `other` at runtime
    let private explainIndistinguishable (com: Compiler) (mine: TaggedUnionField list) (other: TaggedUnionField list) =
        let shared =
            mine
            |> List.choose (fun f -> other |> List.tryFind (fun o -> o.Name = f.Name) |> Option.map (fun o -> f, o))

        match shared |> List.tryFind (fun (f, o) -> f.Type <> o.Type) with
        | None when List.length shared = List.length mine && List.length shared = List.length other ->
            "have the same fields"
        | None -> "differ only by optional fields"
        | Some(f, o) ->
            let reason =
                match tryRuntimeTypeTestKey com f.Type, tryRuntimeTypeTestKey com o.Type with
                | None, _ -> describeUntestableType com f
                | _, None -> describeUntestableType com o
                | Some myKey, Some otherKey when myKey = otherKey ->
                    $"field '%s{f.Name}' has types '%s{f.Display}' and '%s{o.Display}', which look the same at runtime"
                | _ ->
                    let sub, super =
                        if passesTestOf com f.Type o.Type then
                            o, f
                        else
                            f, o

                    $"field '%s{f.Name}' has types '%s{f.Display}' and '%s{o.Display}', and '%s{sub.Display}' is a subtype of '%s{super.Display}'"

            "cannot be told apart at runtime: " + reason

    /// Required members of an interface and the interfaces it inherits, with the names they have at runtime
    let private tryInterfaceMembers (com: Compiler) (typ: Fable.Type) : TaggedUnionField list option =
        let hasRuntimeName (m: Fable.MemberFunctionOrValue) =
            m.Attributes
            |> Seq.forall (fun att ->
                match att.Entity.FullName with
                | Naming.StartsWith Atts.emit _
                | Naming.StartsWith Atts.import _
                | Atts.global_ -> false
                | _ -> true
            )

        let isPlainInterface (ent: Fable.Entity) =
            ent.IsInterface
            && not (hasAttribute Atts.mangle ent)
            && not (ent.FullName.StartsWith("System.", StringComparison.Ordinal))

        let membersOf (ent: Fable.Entity) =
            ent.MembersFunctionsAndValues
            |> Seq.filter (fun m ->
                m.IsInstance
                && not m.IsConstructor
                && not m.IsGetter
                && not m.IsSetter
                && hasRuntimeName m
            )
            |> Seq.map (fun m ->
                {
                    Name =
                        if m.IsProperty then
                            m.DisplayName
                        else
                            m.CompiledName
                    Type =
                        if m.IsProperty then
                            m.ReturnParameter.Type
                        else
                            Fable.Any
                    Display = m.DisplayName
                }
            )

        match typ with
        | Fable.DeclaredType(entRef, _) ->
            match com.TryGetEntity entRef with
            | Some ent when isPlainInterface ent ->
                ent.AllInterfaces
                |> Seq.choose (fun i -> com.TryGetEntity i.Entity)
                |> Seq.filter isPlainInterface
                |> Seq.collect membersOf
                |> Seq.append (membersOf ent)
                |> Seq.distinctBy (fun f -> f.Name)
                |> List.ofSeq
                |> Some
            | _ -> None
        | _ -> None

    /// <summary>Returns the interface type automatically erased for a union using implicit interface inlining.</summary>
    let tryInlinedTaggedUnionCase (com: Compiler) (unionCase: FSharpUnionCase) =
        let ent = FsEnt unionCase.ReturnType.TypeDefinition

        if hasExplicitInlineInterface ent then
            None
        else
            tryInlinedTaggedUnionCaseType com (FsUnionCase unionCase)

    /// Whether the interface of an inlined TypeScriptTaggedUnion case declares the tag member, None when the case is not inlined or the members are unknown
    let inlinedTaggedUnionCaseHasTag (com: Compiler) (tagName: string) (unionCase: FSharpUnionCase) =
        tryInlinedTaggedUnionCase com unionCase
        |> Option.bind (tryInterfaceMembers com)
        |> Option.map (List.exists (fun m -> m.Name = tagName))

    /// One check per other case with the same tag value, or the case the fields cannot exclude
    let deriveDerivedCaseTests
        (com: Compiler)
        (tdef: FSharpEntity)
        (rule: CaseRules)
        (unionCase: FSharpUnionCase)
        : Result<DerivedCaseTest list, FSharpUnionCase * string>
        =
        let fieldsOf (uc: FSharpUnionCase) =
            let explicitType =
                tryInlinedInterface com (FsEnt tdef) (FsUnionCase uc)
                |> Result.defaultValue None

            match explicitType |> Option.orElseWith (fun () -> tryInlinedTaggedUnionCase com uc) with
            | Some typ -> tryInterfaceMembers com typ |> Option.defaultValue []
            | None ->
                uc.Fields
                |> Seq.map (fun fi ->
                    {
                        Name = FsField.FSharpFieldName fi
                        Type = makeType Map.empty fi.FieldType
                        Display = fi.FieldType.Format(FSharpDisplayContext.Empty.WithShortTypeNames(true))
                    }
                )
                |> List.ofSeq

        match tryTaggedUnionTagKey rule unionCase with
        | None -> Ok []
        | Some myTag ->
            let myFields = fieldsOf unionCase

            tdef.UnionCases
            |> Seq.filter (fun uc -> uc.Name <> unionCase.Name && tryTaggedUnionTagKey rule uc = Some myTag)
            |> Seq.fold
                (fun acc other ->
                    match acc with
                    | Error _ -> acc
                    | Ok tests ->
                        let otherFields = fieldsOf other

                        let byCaseTest () =
                            FsUnionCase.CaseTest other |> Option.map DerivedCaseTest.NotCaseTest

                        match
                            tryDistinguishTaggedUnionCase com myFields otherFields
                            |> Option.orElseWith byCaseTest
                        with
                        | Some test -> Ok(tests @ [ test ])
                        | None -> Error(other, explainIndistinguishable com myFields otherFields)
                )
                (Ok [])
            |> Result.map List.distinct

    /// Checks added to the type test of an erased union case, or why the type test is not enough
    [<RequireQualifiedAccess>]
    type ErasedUnionCaseTests =
        | Tests of DerivedCaseTest list
        | Untestable of reason: string
        | Ambiguous of other: FSharpUnionCase * reason: string

    /// Checks that exclude the other cases from this one: negated type tests, interface members, or negated CaseTests
    let deriveErasedUnionCaseTests
        (com: Compiler)
        (tdef: FSharpEntity)
        (unionCase: FSharpUnionCase)
        (payloadType: FSharpUnionCase -> Fable.Type option)
        : ErasedUnionCaseTests
        =
        let display (uc: FSharpUnionCase) =
            uc.Fields[0].FieldType.Format(FSharpDisplayContext.Empty.WithShortTypeNames(true))

        let describeUntestable (uc: FSharpUnionCase) (typ: Fable.Type) kind =
            match typ with
            | Fable.Any -> $"type '%s{display uc}' can hold any value"
            | _ -> $"type '%s{display uc}' is %s{kind}"

        let byCaseTest (other: FSharpUnionCase) =
            FsUnionCase.CaseTest other
            |> Option.map (fun macro ->
                match payloadType other with
                | Some typ when not (FsUnionCase.CaseTestOverridesTypeTest other || isUntestableType com typ) ->
                    DerivedCaseTest.NotCaseTestOfType(typ, macro)
                | _ -> DerivedCaseTest.NotCaseTest macro
            )

        match payloadType unionCase with
        | None -> ErasedUnionCaseTests.Tests []
        | Some myType ->
            let myKind = tryUntestableKind com myType

            let myMembers =
                if myKind.IsSome then
                    tryInterfaceMembers com myType
                else
                    None

            match myKind, myMembers with
            | Some kind, None -> ErasedUnionCaseTests.Untestable(describeUntestable unionCase myType kind)
            | _ ->
                let myKey = tryRuntimeTypeTestKey com myType

                let excludeByType (other: FSharpUnionCase) (otherType: Fable.Type) =
                    let isSubtype = passesTestOf com myType otherType

                    let sameKey = myKey.IsSome && myKey = tryRuntimeTypeTestKey com otherType

                    if not isSubtype && not sameKey then
                        Ok []
                    else
                        match byCaseTest other with
                        | Some test -> Ok [ test ]
                        | None when isSubtype -> Error $"'%s{display other}' is a subtype of '%s{display unionCase}'"
                        | None when display unionCase = display other -> Error $"both have type '%s{display unionCase}'"
                        | None ->
                            Error $"types '%s{display unionCase}' and '%s{display other}' look the same at runtime"

                let excludeByMembers (mine: TaggedUnionField list) (other: FSharpUnionCase) (otherType: Fable.Type) =
                    match tryUntestableKind com otherType with
                    | None -> Ok [ DerivedCaseTest.NotOfType otherType ]
                    | Some otherKind ->
                        let theirs = tryInterfaceMembers com otherType

                        match
                            theirs
                            |> Option.bind (tryDistinguishByPresence mine)
                            |> Option.orElseWith (fun () -> byCaseTest other)
                        with
                        | Some test -> Ok [ test ]
                        | None when theirs.IsSome ->
                            Error
                                $"interfaces '%s{display unionCase}' and '%s{display other}' have no required member that tells them apart"
                        | None -> Error(describeUntestable other otherType otherKind)

                let exclude =
                    match myMembers with
                    | Some mine -> excludeByMembers mine
                    | None -> excludeByType

                tdef.UnionCases
                |> Seq.filter (fun uc -> uc.Name <> unionCase.Name)
                |> Seq.fold
                    (fun acc other ->
                        match acc, payloadType other with
                        | ErasedUnionCaseTests.Tests tests, Some otherType ->
                            match exclude other otherType with
                            | Ok more -> ErasedUnionCaseTests.Tests(tests @ more)
                            | Error reason -> ErasedUnionCaseTests.Ambiguous(other, reason)
                        | _ -> acc
                    )
                    (ErasedUnionCaseTests.Tests [])
                |> function
                    | ErasedUnionCaseTests.Tests tests ->
                        tests
                        |> List.distinct
                        |> List.sortBy (
                            function
                            | DerivedCaseTest.NotOfType _ -> 0
                            | _ -> 1
                        )
                        |> ErasedUnionCaseTests.Tests
                    | result -> result

/// fickl: `[<TypePredicate>]` and `[<TypeAssertion>]`, functions emitted as TypeScript type guards.
/// F# can see a guard as returning an option or a Result of the narrowed argument; the compiled function still returns
/// a boolean or throws, and each F# call converts that back.
module TypeGuards =
    open Helpers
    open TypeHelpers

    [<RequireQualifiedAccess>]
    type GuardReturn =
        /// F# sees what the compiled function returns: bool for a predicate, unit for an assertion
        | Direct
        /// F# sees an option of the argument, Some when the predicate holds
        | Option
        /// F# sees Result<'T, exn> of the argument, Error with what the assertion threw
        | Result

    type TypeGuard =
        {
            ParameterName: string
            /// Index of the guarded parameter in the member's flattened parameters
            ParameterIndex: int
            GuardType: Fable.Type
            Asserts: bool
            Return: GuardReturn
        }

    let private isJsTarget (com: Compiler) =
        com.Options.Language = JavaScript || com.Options.Language = TypeScript

    let private tryGuardAttribute (memb: FSharpMemberOrFunctionOrValue) =
        memb.Attributes
        |> Seq.tryPick (fun att ->
            match (nonAbbreviatedDefinition att.AttributeType).TryFullName with
            | Some Atts.ficklTypePredicate -> Some(att, false)
            | Some Atts.ficklTypeAssertion -> Some(att, true)
            | _ -> None
        )

    let private checkReturn attName asserts (guardType: Fable.Type) (returnType: Fable.Type) =
        match asserts, returnType with
        | false, Fable.Boolean
        | true, Fable.Unit -> Ok GuardReturn.Direct
        | false, Fable.Option(t, _) when t = guardType -> Ok GuardReturn.Option
        | false, Fable.Option _ -> Error $"%s{attName} returns an option, which must be of the predicate type"
        | true, Fable.DeclaredType(ent, [ okType; errorType ]) when ent.FullName = Types.result ->
            match errorType with
            | _ when okType <> guardType ->
                Error $"%s{attName} returns a Result, whose Ok type must be the asserted type"
            | Fable.DeclaredType(errorEnt, _) when errorEnt.FullName = Types.exception_ -> Ok GuardReturn.Result
            | _ -> Error $"%s{attName} returns a Result, whose Error type must be exn"
        | false, _ ->
            Error $"%s{attName} requires the function to return bool, or an option or voption of the predicate type"
        | true, _ -> Error $"%s{attName} requires the function to return unit, or Result<'T, exn> of the asserted type"

    let private checkGuard (memb: FSharpMemberOrFunctionOrValue) (att: FSharpAttribute) asserts =
        let attName =
            if asserts then
                "TypeAssertion"
            else
                "TypePredicate"

        let isAbstract =
            memb.IsDispatchSlot
            || memb.IsOverrideOrExplicitInterfaceImplementation
            || memb.DeclaringEntity |> Option.exists _.IsInterface

        match att.ConstructorArguments |> Seq.map snd |> Seq.toList with
        | _ when isInline memb -> Error $"%s{attName} cannot be applied to an inline function"
        | _ when isAbstract -> Error $"%s{attName} cannot be applied to an abstract, interface or override member"
        | [ :? string as name; :? FSharpType as guardType ] ->
            let parameters = memb.CurriedParameterGroups |> Seq.concat |> Seq.toList

            match parameters |> List.tryFindIndex (fun p -> p.Name = Some name) with
            | None -> Error $"%s{attName} names the parameter '%s{name}', which %s{memb.DisplayName} does not have"
            | Some index ->
                let guardType = makeType Map.empty guardType

                makeType Map.empty memb.ReturnParameter.Type
                |> checkReturn attName asserts guardType
                |> Result.map (fun guardReturn ->
                    {
                        ParameterName = name
                        ParameterIndex = index
                        GuardType = guardType
                        Asserts = asserts
                        Return = guardReturn
                    }
                )
        | _ -> Error $"%s{attName} requires a parameter name and a type"

    /// Reports a misused guard attribute at the member's declaration
    let check (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        if isJsTarget com then
            match tryGuardAttribute memb with
            | Some(att, asserts) ->
                match checkGuard memb att asserts with
                | Error error -> addError com [] (Some(makeRange memb.DeclarationLocation)) error
                | Ok _ -> ()
            | None -> ()

    /// The guard of a member, on JavaScript and TypeScript; other targets compile the F# signature as written
    let tryGet (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        if isJsTarget com then
            tryGuardAttribute memb
            |> Option.bind (fun (att, asserts) -> checkGuard memb att asserts |> Result.toOption)
        else
            None

    let tryGetFromInfo (com: Compiler) (info: Fable.MemberFunctionOrValue) =
        match info with
        | :? FsMemberFunctionOrValue as info -> tryGet com info.FSharpMemberOrFunctionOrValue
        | _ -> None

    /// The type the compiled call returns, in place of the F# return type
    let compiledReturnType (guard: TypeGuard) (fsReturnType: Fable.Type) =
        match guard.Return with
        | GuardReturn.Direct -> fsReturnType
        | GuardReturn.Option -> Fable.Boolean
        | GuardReturn.Result -> Fable.Unit

    /// Turns the F# body of a guard into the body of the compiled function: a boolean from an option, a throw from Error
    let transformBody (com: Compiler) (ctx: Context) (guard: TypeGuard) (body: Fable.Expr) =
        match guard.Return, body.Type with
        | GuardReturn.Option, _ -> Fable.Test(body, Fable.OptionTest true, body.Range)
        | GuardReturn.Result, (Fable.DeclaredType(ent, [ _; errorType ]) as resultType) ->
            let ident = makeTypedIdent resultType (getIdentUniqueName com ctx "result")
            let result = Fable.IdentExpr ident

            let error =
                Fable.Get(result, Fable.UnionFieldInfo.Create(ent, 1, 0, resultType.Generics), errorType, None)

            Fable.Let(
                ident,
                body,
                Fable.IfThenElse(
                    Fable.Test(result, Fable.UnionCaseTest 0, None),
                    Fable.Value(Fable.UnitConstant, None),
                    Fable.Extended(Fable.Throw(Some error, Fable.Unit), body.Range),
                    body.Range
                )
            )
        | _ -> body

    /// Binds the receiver and arguments up to the guarded one, so the guarded argument is evaluated once
    /// and in its original order, though the converted call reads it twice
    let bindArguments
        (com: Compiler)
        (ctx: Context)
        (guard: TypeGuard)
        (callee: Fable.Expr option)
        (args: Fable.Expr list)
        (paramCount: int)
        =
        let index = guard.ParameterIndex + max 0 (List.length args - paramCount)
        let mutable bindings = []

        let bind (expr: Fable.Expr) =
            let ident =
                makeTypedIdent expr.Type (getIdentUniqueName com ctx guard.ParameterName)

            bindings <- (ident, expr) :: bindings
            Fable.IdentExpr ident

        let bindImpure (expr: Fable.Expr) =
            if canHaveSideEffects com expr then
                bind expr
            else
                expr

        let callee = callee |> Option.map bindImpure

        let args =
            args
            |> List.mapi (fun i arg ->
                if i < index then
                    bindImpure arg
                elif i = index then
                    match arg with
                    | Fable.IdentExpr ident when not ident.IsMutable -> arg
                    | Fable.Value _ when not (canHaveSideEffects com arg) -> arg
                    | _ -> bind arg
                else
                    arg
            )

        callee, args, List.tryItem index args, List.rev bindings

    /// `as T` in TypeScript, from any, since a guard without TypeScript types does not narrow its argument
    let private narrowed (com: Compiler) r (typ: Fable.Type) (guarded: Fable.Expr) =
        let castTo typ expr =
            let info = { Fable.CallInfo.Create(args = [ expr ]) with Tags = [ "downcast" ] }
            Fable.Call(makeImportLib com Fable.Any "downcast" "Util", info, typ, r)

        guarded |> castTo Fable.Any |> castTo typ

    /// Converts the compiled call to what F# sees: Some or None from the boolean, Ok or Error from the assertion
    let transformCall
        (com: Compiler)
        r
        (guard: TypeGuard)
        (fsReturnType: Fable.Type)
        (call: Fable.Expr)
        (guarded: Fable.Expr)
        =
        match guard.Return, fsReturnType with
        | GuardReturn.Option, Fable.Option(t, isStruct) ->
            let some =
                Fable.Value(Fable.NewOption(Some(narrowed com r t guarded), t, isStruct), r)

            Fable.IfThenElse(call, some, Fable.Value(Fable.NewOption(None, t, isStruct), r), r)
        | GuardReturn.Result, Fable.DeclaredType(ent, ([ t; errorType ] as genArgs)) ->
            let errorIdent = makeTypedIdent errorType "error"

            let ok =
                Fable.Value(Fable.NewUnion([ narrowed com r t guarded ], 0, ent, genArgs), r)

            let error =
                Fable.Value(Fable.NewUnion([ Fable.IdentExpr errorIdent ], 1, ent, genArgs), r)

            Fable.TryCatch(Fable.Sequential [ call; ok ], Some(errorIdent, error), None, r)
        | _ -> call

/// fickl: `[<TaggedTemplate>]`, an imported, global or emitted JS tag called with an F# interpolated string
module TaggedTemplates =
    open Helpers
    open Util

    let private hasAttribute (memb: FSharpMemberOrFunctionOrValue) =
        memb.Attributes
        |> Seq.exists (fun att ->
            (nonAbbreviatedDefinition att.AttributeType).TryFullName = Some Atts.ficklTaggedTemplate
        )

    let private isFormattableString (p: FSharpParameter) =
        let t = nonAbbreviatedType p.Type

        t.HasTypeDefinition
        && t.TypeDefinition.TryFullName = Some "System.FormattableString"

    /// The tag the template is called with: the imported or global value, or an emitted expression without arguments
    let private tryTag (com: Compiler) (memb: FSharpMemberOrFunctionOrValue) =
        match tryGlobalOrImportedMember com Fable.Any memb with
        | Some tag -> Ok tag
        | None ->
            memb.Attributes
            |> Seq.tryPick (fun att ->
                match att.AttributeType.TryFullName with
                | Some Atts.emitAttr ->
                    match tryAttribConsArg att 0 "" tryString with
                    | macro when macro.Contains("$") ->
                        Some(Error "TaggedTemplate cannot be combined with an Emit macro that has placeholders")
                    | macro ->
                        let info: Fable.EmitInfo =
                            {
                                Macro = macro
                                IsStatement = false
                                CallInfo = Fable.CallInfo.Create()
                            }

                        Some(Ok(Fable.Emit(info, Fable.Any, None)))
                | _ -> None
            )
            |> Option.defaultValue (Error "TaggedTemplate requires an Import, Global or Emit attribute on the tag")

    let private check (memb: FSharpMemberOrFunctionOrValue) (callee: Fable.Expr option) (args: Fable.Expr list) =
        match List.ofSeq memb.CurriedParameterGroups, callee, args with
        | _, Some _, _ -> Error "TaggedTemplate applies to module values and functions, not to methods"
        | [ group ], None, [ _ ] when group.Count = 1 && isFormattableString group[0] -> Ok()
        | _ -> Error "TaggedTemplate requires a single parameter of type FormattableString"

    /// `tag`...``, for a call of a `[<TaggedTemplate>]` binding on JavaScript and TypeScript
    let tryTransformCall
        (com: Compiler)
        (ctx: Context)
        r
        (typ: Fable.Type)
        (memb: FSharpMemberOrFunctionOrValue)
        (callee: Fable.Expr option)
        (args: Fable.Expr list)
        =
        let isJsTarget =
            com.Options.Language = JavaScript || com.Options.Language = TypeScript

        if not isJsTarget || not (hasAttribute memb) then
            None
        else
            let fail error =
                addErrorAndReturnNull com ctx.InlinePath r error |> Some

            match check memb callee args |> Result.bind (fun () -> tryTag com memb) with
            | Error error -> fail error
            | Ok tag ->
                addWatchDependencyFromMember com memb

                match args with
                // `fmtWith` would format the values, which the tag receives as they are
                | [ MaybeCasted(Fable.Value(Fable.StringTemplate(Some(Fable.Call _), _, _), _)) ] ->
                    fail "A tagged template cannot have format specifiers, such as {x:N2}"
                | [ MaybeCasted(Fable.Value(Fable.StringTemplate(Some _, parts, values), templateRange)) ] ->
                    let template =
                        Fable.Value(Fable.StringTemplate(Some tag, parts, values), templateRange)

                    Fable.TypeCast(template, typ) |> Some
                // A FormattableString value: its strings array is the one the template literal was tagged with
                | [ formattable ] ->
                    let call formattable =
                        let info: Fable.EmitInfo =
                            {
                                Macro = "$0($1.strs, ...$1.args)"
                                IsStatement = false
                                CallInfo = Fable.CallInfo.Create(args = [ tag; formattable ])
                            }

                        Fable.Emit(info, typ, r)

                    if canHaveSideEffects com formattable then
                        let ident = makeTypedIdent formattable.Type (getIdentUniqueName com ctx "template")

                        Fable.Let(ident, formattable, call (Fable.IdentExpr ident)) |> Some
                    else
                        call formattable |> Some
                | _ -> None
