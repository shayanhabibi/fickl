module Fable.Transforms.FableTransforms

open Fable
open Fable.AST.Fable

let private walkCapturedIdents (f: string -> bool) expr =
    let exprs = FSharp.Collections.ResizeArray [| struct (false, expr) |]
    let mutable index = 0
    let mutable found = false

    while not found && index < exprs.Count do
        let struct (isClosure, expr) = exprs[index]
        index <- index + 1

        match expr with
        | IdentExpr ident when isClosure -> found <- f ident.Name
        | Lambda(_, body, _) -> exprs.Add(struct (true, body))
        | Delegate(_, body, _, _) -> exprs.Add(struct (true, body))
        | ObjectExpr(members, _, baseCall) ->
            members
            |> List.iter (fun memberDecl -> exprs.Add(struct (true, memberDecl.Body)))

            baseCall
            |> Option.iter (fun baseCall -> exprs.Add(struct (isClosure, baseCall)))
        | e ->
            getSubExpressions e
            |> List.iter (fun subExpr -> exprs.Add(struct (isClosure, subExpr)))

    found

let getCapturedNames expr =
    let capturedNames = System.Collections.Generic.HashSet<string>()

    walkCapturedIdents
        (fun identName ->
            capturedNames.Add(identName) |> ignore
            false
        )
        expr
    |> ignore

    capturedNames |> Seq.toList

let isIdentCaptured identName expr =
    walkCapturedIdents (fun candidate -> candidate = identName) expr

/// Whether the identifier is referenced from a part of a loop that runs once per iteration.
let isIdentReferencedInLoop identName expr =
    let isReferenced e =
        e
        |> deepExists (
            function
            | IdentExpr id -> id.Name = identName
            | _ -> false
        )

    expr
    |> deepExists (
        function
        | WhileLoop(guard, body, _) -> isReferenced guard || isReferenced body
        | ForLoop(_, _, limit, body, _, _) -> isReferenced limit || isReferenced body
        | _ -> false
    )

let isUnitArg (ident: Ident) =
    ident.IsCompilerGenerated
    && ident.Type = Unit
    && (ident.DisplayName.StartsWith("unitVar", System.StringComparison.Ordinal)
        || ident.DisplayName.Contains("@"))

let discardUnitArg (genArgs: Type list) (args: Ident list) =
    match genArgs, args with
    | [ Unit ], [ arg ] -> args // don't drop unit arg when generic arg is unit
    | _ ->
        match args with
        | [] -> []
        | [ arg ] when isUnitArg arg -> []
        | [ thisArg; arg ] when thisArg.IsThisArgument && isUnitArg arg -> [ thisArg ]
        | args -> args

let discardThisArg (args: Ident list) =
    match args with
    | thisArg :: args when thisArg.IsThisArgument -> args
    | _ -> args

let isTailRecursive (com: Compiler) name (args: Ident list) body =
    let mutable isTailRec = true
    let mutable isRecursive = false

    let args = args |> discardUnitArg [] |> discardThisArg
    let argTypes = args |> List.map (fun arg -> arg.Type)

    let rec loop inTailPos e =
        match e with
        | CurriedApply(IdentExpr id, callArgs, _, _) ->
            let callArgTypes = callArgs |> List.map (fun arg -> arg.Type)

            if name = id.Name && argTypes = callArgTypes then
                isRecursive <- true
                isTailRec <- isTailRec && inTailPos

            getSubExpressions e |> List.iter (loop false)
        | Call(IdentExpr id, info, _, _) ->
            let callArgTypes = info.Args |> List.map (fun arg -> arg.Type)

            let isNameEqual =
                match Option.bind com.TryGetMember info.MemberRef with
                | Some memb -> name = memb.FullName
                | None -> name = id.Name

            if isNameEqual && argTypes = callArgTypes then
                isRecursive <- true
                isTailRec <- isTailRec && inTailPos

            getSubExpressions e |> List.iter (loop false)
        | Sequential exprs ->
            let lastIndex = (List.length exprs) - 1
            exprs |> List.iteri (fun i e -> loop (inTailPos && i = lastIndex) e)
        | Let(_, value, body) ->
            loop false value
            loop inTailPos body
        | LetRec(bindings, body) ->
            List.map snd bindings |> List.iter (loop false)
            loop inTailPos body
        | IfThenElse(cond, thenExpr, elseExpr, _) ->
            loop false cond
            loop inTailPos thenExpr
            loop inTailPos elseExpr
        | DecisionTree(expr, targets) ->
            loop false expr
            List.map snd targets |> List.iter (loop inTailPos)
        | e -> getSubExpressions e |> List.iter (loop false)

    loop true body
    isTailRec <- isTailRec && isRecursive
    isRecursive, isTailRec

let replaceValues replacements expr =
    if Map.isEmpty replacements then
        expr
    else
        expr
        |> visitFromInsideOut (
            function
            | IdentExpr id as e ->
                match Map.tryFind id.Name replacements with
                | Some e -> e
                | None -> e
            | e -> e
        )

let replaceValuesAndGenArgs (replacements: Map<string, Expr>) expr =
    if Map.isEmpty replacements then
        expr
    else
        expr
        |> visitFromInsideOut (
            function
            | IdentExpr id as e ->
                match Map.tryFind id.Name replacements with
                | Some e ->
                    if typeEquals true e.Type id.Type then
                        e
                    else
                        extractGenericArgs e id.Type |> replaceGenericArgs e
                | None -> e
            | e -> e
        )

let replaceNames replacements expr =
    if Map.isEmpty replacements then
        expr
    else
        expr
        |> visitFromInsideOut (
            function
            | IdentExpr id as e ->
                match Map.tryFind id.Name replacements with
                | Some name -> { id with Name = name } |> IdentExpr
                | None -> e
            | e -> e
        )

let countReferencesUntil limit identName body =
    let mutable count = 0

    body
    |> deepExists (
        function
        | IdentExpr id2 when id2.Name = identName ->
            count <- count + 1
            count >= limit
        | _ -> false
    )
    |> ignore

    count

let referencesMutableIdent body =
    body
    |> deepExists (
        function
        | IdentExpr id -> id.IsMutable
        | _ -> false
    )

let noSideEffectBeforeIdent identName expr =
    let mutable sideEffect = false

    let orSideEffect found =
        if found then
            true
        else
            sideEffect <- true
            true

    let rec findIdentOrSideEffect =
        function
        | Unresolved _ -> false
        | IdentExpr id ->
            if id.Name = identName then
                true
            elif id.IsMutable then
                sideEffect <- true
                true
            else
                false
        // If the field is mutable we cannot inline, see #2683
        | Get(e, FieldGet info, _, _) ->
            if info.CanHaveSideEffects then
                sideEffect <- true
                true
            else
                findIdentOrSideEffect e
        // We don't have enough information here, so just assume there's a side effect just in case
        | Get(_, ExprGet _, _, _) ->
            sideEffect <- true
            true
        | Get(e, (TupleIndex _ | UnionField _ | UnionTag | ListHead | ListTail | OptionValue), _, _) ->
            findIdentOrSideEffect e
        | Import _
        | Lambda _
        | Delegate _
        | Quote _ -> false
        // Nothing after a throw runs, so an ident that is not inside the thrown expression is out of reach
        | Extended(Throw(Some e, _), _) -> findIdentOrSideEffect e |> orSideEffect
        | Extended(Throw(None, _), _) ->
            sideEffect <- true
            true
        | Extended(Debugger, _) -> true
        | Extended(Curry(e, _), _) -> findIdentOrSideEffect e
        | CurriedApply(callee, args, _, _) -> callee :: args |> findIdentOrSideEffectInList |> orSideEffect
        | Call(e1, info, _, _) ->
            match info.Tags, info.Args with
            // HACK: let beta reduction jump over keyValueList/createObj in Fable.React
            | Tags.Contains "pojo", IdentExpr i :: _ -> i.Name = identName
            | _ ->
                e1 :: (Option.toList info.ThisArg) @ info.Args
                |> findIdentOrSideEffectInList
                |> orSideEffect
        | Operation(kind, _, _, _) ->
            match kind with
            | Unary(_, operand) -> findIdentOrSideEffect operand
            | Binary(_, left, right) -> findIdentOrSideEffect left || findIdentOrSideEffect right
            // The right operand only runs for some values of the left one, like the branches of IfThenElse
            | Logical(_, left, _) ->
                if findIdentOrSideEffect left then
                    true
                else
                    sideEffect <- true
                    true
        | Value(value, _) ->
            match value with
            | ThisValue _
            | BaseValue _
            | TypeInfo _
            | Null _
            | UnitConstant
            | NumberConstant _
            | BoolConstant _
            | CharConstant _
            | StringConstant _
            | RegexConstant _ -> false
            | NewList(None, _)
            | NewOption(None, _, _) -> false
            | NewOption(Some e, _, _) -> findIdentOrSideEffect e
            | NewList(Some(h, t), _) -> findIdentOrSideEffect h || findIdentOrSideEffect t
            | NewArray(kind, _, _) ->
                match kind with
                | ArrayValues exprs -> findIdentOrSideEffectInList exprs
                | ArrayAlloc e
                | ArrayFrom e -> findIdentOrSideEffect e
            | StringTemplate(_, _, exprs)
            | NewTuple(exprs, _)
            | NewUnion(exprs, _, _, _)
            | NewRecord(exprs, _, _)
            | NewAnonymousRecord(exprs, _, _, _) -> findIdentOrSideEffectInList exprs
        | Sequential exprs -> findIdentOrSideEffectInList exprs
        | Let(_, v, b) -> findIdentOrSideEffect v || findIdentOrSideEffect b
        | TypeCast(e, _)
        | Test(e, _, _) -> findIdentOrSideEffect e
        // Only `cond` always runs; `thenExpr`/`elseExpr` are conditional, so treat them like
        // WhileLoop/ForLoop/TryCatch/DecisionTree below (opaque, assume unsafe).
        | IfThenElse(cond, _, _, _) ->
            if findIdentOrSideEffect cond then
                true
            else
                sideEffect <- true
                true
        // TODO: Check member bodies in ObjectExpr
        | ObjectExpr _
        | LetRec _
        | Emit _
        | Set _
        | DecisionTree _
        | DecisionTreeSuccess _ // Check sub expressions here?
        | WhileLoop _
        | ForLoop _
        | TryCatch _ ->
            sideEffect <- true
            true

    and findIdentOrSideEffectInList exprs = List.exists findIdentOrSideEffect exprs

    findIdentOrSideEffect expr && not sideEffect

/// A binding referenced from inside a quotation must not be inlined. `visit`
/// deliberately does not rewrite quoted expressions, so the substitution would
/// never reach that reference, and removing the binding would leave the captured
/// value dangling.
let isReferencedInsideQuote identName body =
    body
    |> deepExists (
        function
        | Quote(quotedExpr, _, _) -> countReferencesUntil 1 identName quotedExpr >= 1
        | _ -> false
    )

/// fickl: the value of a binding marked with `JsInterop.keepBinding`, which stays a named binding
[<return: Struct>]
let (|KeptBinding|_|) expr =
    match expr with
    | Emit({
               Macro = "$0"
               CallInfo = { Args = [ value ] } as info
           },
           _,
           _) when List.contains "fickl-keep-binding" info.Tags -> ValueSome value
    | _ -> ValueNone

let canInlineArg (com: Compiler) identName value body =
    if isReferencedInsideQuote identName body then
        false
    else

        match value with
        | Value((Null _ | UnitConstant | TypeInfo _ | BoolConstant _ | NumberConstant _ | CharConstant _), _) -> true
        | Value(StringConstant s, _) ->
            match com.Options.Language with
            | Python ->
                // Only inline short strings if they're referenced at most once,
                // to avoid duplicating the literal in generated code (which can cause
                // issues like property access on string literals in Python)
                s.Length < 100 && countReferencesUntil 2 identName body <= 1
            | _ -> s.Length < 100
        | _ ->
            let refCount = countReferencesUntil 2 identName body

            // Don't inline values that create new mutable state (e.g. ResizeArray(), mutable arrays)
            // into closures: even though creation is side-effect-free, inlining into a closure
            // called multiple times would create a new instance per call instead of sharing the
            // single captured instance. The same holds for a loop body, which runs once per iteration
            let createsMutableState =
                match value with
                | Value(NewArray(_, _, kind), _) ->
                    match kind with
                    | MutableArray
                    | ResizeArray -> true
                    | ImmutableArray -> false
                | _ -> false

            (refCount <= 1
             && not (canHaveSideEffects com value)
             && not (
                 createsMutableState
                 && (isIdentCaptured identName body || isIdentReferencedInLoop identName body)
             ))
            // If it can have side effects, make sure is at least referenced once so the expression is not erased
            || (refCount = 1
                && noSideEffectBeforeIdent identName body
                && not (isIdentCaptured identName body))

/// fickl: whether evaluating the expression has no effect and reads nothing that can change, so that it gives the
/// same result wherever it is evaluated. Unlike `canHaveSideEffects` it accepts an expression that creates a value
let rec private isOrderIndependent (com: Compiler) expr =
    match expr with
    | TypeCast(e, _) -> isOrderIndependent com e
    | Value(kind, _) ->
        match kind with
        | NewArray(ArrayValues exprs, _, _)
        | NewTuple(exprs, _)
        | NewUnion(exprs, _, _, _)
        | NewRecord(exprs, _, _)
        | NewAnonymousRecord(exprs, _, _, _) -> List.forall (isOrderIndependent com) exprs
        | NewList(Some(head, tail), _) -> isOrderIndependent com head && isOrderIndependent com tail
        | NewOption(Some e, _, _) -> isOrderIndependent com e
        | _ -> not (canHaveSideEffects com expr)
    | ObjectExpr([], _, None) -> true
    // `null` of a type that is not known to be nullable
    | Call(Import({
                      Selector = "defaultOf"
                      Kind = LibraryImport _
                  },
                  _,
                  _),
           {
               ThisArg = None
               Args = []
           },
           _,
           _) -> true
    // `createObj [ "key", value ]`
    | Call(Import _,
           {
               ThisArg = None
               Args = [ Replacements.Util.ArrayOrListLiteral(fields, _) ]
               Tags = Tags.Contains "pojo"
           },
           _,
           _) -> List.forall (isOrderIndependent com) fields
    // A value of a module, which is a call without arguments until the backend prints it
    | Call((IdentExpr _ | Import _ as callee),
           ({
                ThisArg = None
                Args = []
            } as info),
           _,
           _) when List.contains "value" info.Tags ->
        let isMutable =
            match callee with
            | IdentExpr id -> id.IsMutable
            | _ -> false

        not isMutable
        && not (info.MemberRef |> Option.bind com.TryGetMember |> Option.exists _.IsMutable)
    | e -> not (canHaveSideEffects com e)

/// fickl: `let xs = [ a; b ] in f(x, ...xs)` can be `f(x, a, b)` when `xs` is only read by that spread, since the
/// collection is then never seen. JavaScript evaluates the callee and the arguments from left to right, so moving
/// the elements after them keeps the order only when one side cannot tell: either the elements or everything
/// evaluated between the binding and the spread is order independent (#311)
let canInlineSpreadLiteral (com: Compiler) (ident: Ident) elements body =
    let isSpreadOfIdent (info: CallInfo) =
        match List.tryLast info.Args with
        | Some(MaybeCasted(IdentExpr id)) when id.Name = ident.Name ->
            info.MemberRef |> Option.bind com.TryGetMember |> Option.exists _.HasSpread
        | _ -> false

    // The method read off an object is fixed in F#, so reading it is not something the elements can change
    let isCalleeOrderIndependent (info: CallInfo) callee =
        match callee with
        | Get(target, FieldGet fieldInfo, _, _) when not fieldInfo.IsMutable ->
            isOrderIndependent com target
            && info.MemberRef
               |> Option.bind com.TryGetMember
               |> Option.exists (fun memb -> not memb.IsGetter && not memb.IsSetter)
        | callee -> isOrderIndependent com callee

    let rec precedingIsOrderIndependent expr =
        match expr with
        | TypeCast(e, _) -> precedingIsOrderIndependent e
        | Let(_, value, letBody) ->
            match precedingIsOrderIndependent letBody with
            | Some isIndependent -> Some(isIndependent && isOrderIndependent com value)
            | None -> None
        | Call(callee, info, _, _) when isSpreadOfIdent info ->
            let args = List.take (info.Args.Length - 1) info.Args

            (isCalleeOrderIndependent info callee
             && Option.forall (isOrderIndependent com) info.ThisArg
             && List.forall (isOrderIndependent com) args)
            |> Some
        | _ -> None

    match com.Options.Language with
    | JavaScript
    | TypeScript when not ident.IsMutable && countReferencesUntil 2 ident.Name body = 1 ->
        match precedingIsOrderIndependent body with
        | Some precedingIsIndependent -> precedingIsIndependent || List.forall (isOrderIndependent com) elements
        | None -> false
    | _ -> false

/// Returns arity of lambda (or lambda option) types
let (|Arity|) typ =
    let rec getArity arity =
        function
        | LambdaType(_, returnType) -> getArity (arity + 1) returnType
        | _ -> arity

    match typ with
    | MaybeOption(LambdaType(_, returnType)) -> getArity 1 returnType
    | _ -> 0

/// Returns arity of lambda (or lambda option) and uncurried type
let private uncurryType' typ =
    let rec uncurryType' accArity accArgs =
        function
        | LambdaType(arg, returnType) -> uncurryType' (accArity + 1) (arg :: accArgs) returnType
        | returnType ->
            let argTypes = List.rev accArgs

            let uncurried =
                match typ with
                | Option(_, isStruct) -> Option(DelegateType(argTypes, returnType), isStruct)
                | _ -> DelegateType(argTypes, returnType)

            accArity, uncurried

    match typ with
    | MaybeOption(LambdaType(arg, returnType)) -> uncurryType' 1 [ arg ] returnType
    | _ -> 0, typ

let uncurryType typ = uncurryType' typ |> snd

module private Transforms =
    [<return: Struct>]
    let rec (|ImmediatelyApplicable|_|) appliedArgsLen expr =
        if appliedArgsLen = 0 then
            ValueNone
        else
            match expr with
            | Lambda(arg, body, _) ->
                let appliedArgsLen = appliedArgsLen - 1

                if appliedArgsLen = 0 then
                    ValueSome([ arg ], body)
                else
                    match body with
                    | ImmediatelyApplicable appliedArgsLen (args, body) -> ValueSome(arg :: args, body)
                    | _ -> ValueSome([ arg ], body)
            // If the lambda is immediately applied we don't need the closures
            | NestedRevLets(bindings, Lambda(arg, body, _)) ->
                let body = List.fold (fun body (i, v) -> Let(i, v, body)) body bindings

                let appliedArgsLen = appliedArgsLen - 1

                if appliedArgsLen = 0 then
                    ValueSome([ arg ], body)
                else
                    match body with
                    | ImmediatelyApplicable appliedArgsLen (args, body) -> ValueSome(arg :: args, body)
                    | _ -> ValueSome([ arg ], body)
            | _ -> ValueNone

    let tryInlineBinding (com: Compiler) (ident: Ident) value letBody =
        let readsMutableValue callee =
            match callee with
            | IdentExpr id -> id.IsMutable
            | Import({ Kind = MemberImport memberRef }, _, _) ->
                com.TryGetMember(memberRef) |> Option.exists (fun memb -> memb.IsMutable)
            | _ -> false

        let canInlineBinding =
            match value with
            | KeptBinding _ -> false
            | Import(i, _, _) -> i.IsCompilerGenerated
            // fickl: reading a mutable value of another file is a call of an import, which tells nothing about the
            // value changing, so it must not be moved past side effects
            | Call(Import _, info, _, _) when
                List.isEmpty info.Args
                && List.contains "value" info.Tags
                && info.MemberRef |> Option.bind com.TryGetMember |> Option.exists _.IsMutable
                ->
                canInlineArg com ident.Name value letBody
            | Call(callee, info, _, _) when List.isEmpty info.Args && List.contains "value" info.Tags ->
                if readsMutableValue callee then
                    canInlineArg com ident.Name value letBody
                else
                    canInlineArg com ident.Name callee letBody
            // Replace non-recursive lambda bindings
            | NestedLambda(_args, lambdaBody, _name) ->
                match lambdaBody with
                | Import(i, _, _) -> i.IsCompilerGenerated
                // Check the lambda doesn't reference itself recursively
                | _ ->
                    countReferencesUntil 1 ident.Name lambdaBody = 0
                    && canInlineArg com ident.Name value letBody
            | _ -> canInlineArg com ident.Name value letBody

        if canInlineBinding then
            let value =
                match value with
                // Ident becomes the name of the function (mainly used for tail call optimizations)
                | Lambda(arg, funBody, _) -> Lambda(arg, funBody, Some ident.Name)
                | Delegate(args, funBody, _, tags) -> Delegate(args, funBody, Some ident.Name, tags)
                | value -> value

            Some(ident, value)
        else
            None

    let applyArgs com r t (args: Ident list) (argExprs: Expr list) body =
        let argsLen = args.Length
        let argExprsLen = argExprs.Length

        let appliedArgs, restArgs, appliedArgExprs, restArgExprs =
            if argsLen = argExprs.Length then
                args, [], argExprs, []
            elif argsLen < argExprsLen then
                let appliedArgExprs, restArgExprs = List.splitAt argsLen argExprs

                args, [], appliedArgExprs, restArgExprs
            else
                let appliedArgs, restArgs = List.splitAt argsLen args
                appliedArgs, restArgs, argExprs, []

        let bindings, replacements =
            (([], Map.empty), appliedArgs, appliedArgExprs)
            |||> List.fold2 (fun (bindings, replacements) ident expr ->
                match tryInlineBinding com ident expr body with
                | Some(ident, expr) -> bindings, Map.add ident.Name expr replacements
                | None -> (ident, expr) :: bindings, replacements
            )

        let body = replaceValues replacements body
        let body = List.fold (fun body (i, v) -> Let(i, v, body)) body bindings

        match restArgs, restArgExprs with
        | [], [] -> body
        | [], restArgExprs -> CurriedApply(body, restArgExprs, t, r)
        | restArgs, _ -> makeLambda restArgs body

    let rec lambdaBetaReduction (com: Compiler) e =
        match e with
        | Call(Delegate(args, body, _, tags), info, t, r) when
            List.sameLength args info.Args && not (List.contains "not-arrow" tags)
            ->
            let body = visitFromOutsideIn (lambdaBetaReduction com) body

            let thisArgExpr =
                info.ThisArg |> Option.map (visitFromOutsideIn (lambdaBetaReduction com))

            let argExprs = info.Args |> List.map (visitFromOutsideIn (lambdaBetaReduction com))

            let info =
                { info with
                    ThisArg = thisArgExpr
                    Args = argExprs
                }

            applyArgs com r t args info.Args body |> Some

        | NestedApply(applied, argExprs, t, r) ->
            match applied with
            | ImmediatelyApplicable argExprs.Length (args, body) ->
                let argExprs = argExprs |> List.map (visitFromOutsideIn (lambdaBetaReduction com))

                let body = visitFromOutsideIn (lambdaBetaReduction com) body
                applyArgs com r t args argExprs body |> Some
            | _ -> None
        | _ -> None

    let bindingBetaReduction (com: Compiler) e =
        // Don't erase user-declared bindings in debug mode for better output
        let isErasingCandidate (ident: Ident) =
            (not com.Options.DebugMode) || ident.IsCompilerGenerated

        match e with
        | Let(_, KeptBinding _, _) -> e
        | Let(ident, value, letBody) when
            (not ident.IsMutable)
            && isErasingCandidate ident
            && countReferencesUntil 1 ident.Name letBody = 0
            && canHaveSideEffects com value
            && not (com.Options.Language = Rust)  // Rust emits warnings on missing bindings
            ->
            // The binding is never read but its value may have side effects (e.g. residue from
            // inlining CE builder methods like `Combine`/`Run` that discard their argument).
            // Keep evaluating it for its effects, but drop the now-useless named binding.
            match letBody with
            | Sequential exprs -> Sequential(value :: exprs)
            | letBody -> Sequential [ value; letBody ]
        // fickl: --debugPipelines binds the result of a pipeline stage so that it stays a statement. A result
        // that nothing reads, as in `f x |> ignore`, is treated like any other binding
        | Let(ident, _, letBody) when
            Fickl.Options.isPipelineStage com.Options.Define ident.IsCompilerGenerated ident.Name
            && countReferencesUntil 1 ident.Name letBody > 0
            ->
            e
        | Let(ident, value, letBody) when (not ident.IsMutable) && isErasingCandidate ident ->
            match tryInlineBinding com ident value letBody with
            | Some(ident, value) ->
                // Sometimes we inline a local generic function, so we need to check
                // if the replaced ident has the concrete type. This happens in FSharp2Fable step,
                // see FSharpExprPatterns.CallWithWitnesses
                replaceValuesAndGenArgs (Map [ ident.Name, value ]) letBody
            | None ->
                match value with
                | Replacements.Util.ArrayOrListLiteral(elements, _) when
                    canInlineSpreadLiteral com ident elements letBody
                    ->
                    replaceValues (Map [ ident.Name, value ]) letBody
                | _ -> e
        | e -> e

    /// Once no pass can inline the binding any more, the marker has done its job
    let unwrapKeptBinding (_com: Compiler) e =
        match e with
        | KeptBinding value -> value
        | e -> e

    let typeEqualsAtCompileTime t1 t2 =
        let stripMeasure =
            function
            | Number(kind, NumberInfo.IsMeasure _) -> Number(kind, NumberInfo.Empty)
            | t -> t

        typeEquals true (stripMeasure t1) (stripMeasure t2)

    let rec tryEqualsAtCompileTime a b =
        match a, b with
        | Value(TypeInfo(a, []), _), Value(TypeInfo(b, []), _) -> typeEqualsAtCompileTime a b |> Some
        | Value(Null _, _), Value(Null _, _)
        | Value(UnitConstant, _), Value(UnitConstant, _) -> Some true
        | Value(BoolConstant a, _), Value(BoolConstant b, _) -> Some(a = b)
        | Value(CharConstant a, _), Value(CharConstant b, _) -> Some(a = b)
        | Value(StringConstant a, _), Value(StringConstant b, _) -> Some(a = b)
        | Value(NumberConstant(a, _), _), Value(NumberConstant(b, _), _) -> Some(a = b)
        | Value(NewOption(None, _, _), _), Value(NewOption(None, _, _), _) -> Some true
        | Value(NewOption(Some a, _, _), _), Value(NewOption(Some b, _, _), _) -> tryEqualsAtCompileTime a b
        // fickl: a TypeScript StringEnum case is its literal cast to the enum type (#442)
        | TypeCast(Value(StringConstant _, _) as a, _), b
        | a, TypeCast(Value(StringConstant _, _) as b, _) -> tryEqualsAtCompileTime a b
        | _ -> None

    let operationReduction (_com: Compiler) e =
        match e with
        // TODO: Other binary operations and numeric types
        | Operation(Binary(AST.BinaryPlus, v1, v2), _, _, _) ->
            match v1, v2 with
            | Value(StringConstant v1, r1), Value(StringConstant v2, r2) ->
                Value(StringConstant(v1 + v2), addRanges [ r1; r2 ])
            // Assume NumberKind and NumberInfo are the same
            | Value(NumberConstant(NumberValue.Int32 v1, NumberInfo.Empty), r1),
              Value(NumberConstant(NumberValue.Int32 v2, NumberInfo.Empty), r2) ->
                Value(NumberConstant(NumberValue.Int32(v1 + v2), NumberInfo.Empty), addRanges [ r1; r2 ])
            | _ -> e
        | Operation(Binary(AST.BinaryOrBitwise,
                           (Value(NumberConstant(NumberValue.Int32 _, NumberInfo.Empty), _) as v),
                           Value(NumberConstant(NumberValue.Int32 0, NumberInfo.Empty), _)),
                    _,
                    _,
                    _) -> v

        | Operation(Logical(AST.LogicalAnd, (Value(BoolConstant b, _) as v1), v2), [], _, _) ->
            if b then
                v2
            else
                v1
        | Operation(Logical(AST.LogicalAnd, v1, (Value(BoolConstant b, _) as v2)), [], _, _) ->
            if b then
                v1
            else
                v2
        | Operation(Logical(AST.LogicalOr, (Value(BoolConstant b, _) as v1), v2), [], _, _) ->
            if b then
                v1
            else
                v2
        | Operation(Logical(AST.LogicalOr, v1, (Value(BoolConstant b, _) as v2)), [], _, _) ->
            if b then
                v2
            else
                v1

        | Operation(Unary(AST.UnaryNot, Value(BoolConstant b, r)), [], _, _) -> Value(BoolConstant(not b), r)

        | Operation(Binary((AST.BinaryEqual | AST.BinaryUnequal as op), v1, v2), [], _, _) ->
            let isNot = op = AST.BinaryUnequal

            tryEqualsAtCompileTime v1 v2
            |> Option.map (fun b ->
                (if isNot then
                     not b
                 else
                     b)
                |> makeBoolConst
            )
            |> Option.defaultValue e

        | Test(expr, kind, _) ->
            match kind, expr with
            // This optimization doesn't work well with erased unions
            // | TypeTest typ, expr ->
            //     typeEqualsAtCompileTime typ expr.Type |> makeBoolConst
            | OptionTest isSome, Value(NewOption(expr, _, _), _) -> isSome = Option.isSome expr |> makeBoolConst
            | ListTest isCons, Value(NewList(headAndTail, _), _) -> isCons = Option.isSome headAndTail |> makeBoolConst
            | UnionCaseTest tag1, Value(NewUnion(_, tag2, _, _), _) -> tag1 = tag2 |> makeBoolConst
            | _ -> e

        | IfThenElse(Value(BoolConstant b, _), thenExpr, elseExpr, _) ->
            if b then
                thenExpr
            else
                elseExpr

        | _ -> e

    let curryIdentsInBody replacements body =
        visitFromInsideOut
            (function
            | IdentExpr id as e ->
                match Map.tryFind id.Name replacements with
                | Some arity -> Extended(Curry(e, arity), e.Range)
                | None -> e
            | e -> e)
            body

    // fickl: flags, one per flattened parameter, for parameters marked [<Curried>] on the member
    // or on the abstract slot it implements
    let curriedParams (com: Compiler) (memb: MemberFunctionOrValue) =
        let flags (m: MemberFunctionOrValue) =
            m.CurriedParameterGroups
            |> List.concat
            |> List.map (fun p -> p.Attributes |> Seq.exists (fun att -> att.Entity.FullName = Atts.ficklCurried))

        let paramTypes (m: MemberFunctionOrValue) =
            m.CurriedParameterGroups |> List.concat |> List.map _.Type

        let ownTypes = paramTypes memb

        // Only parameters that can receive a function are uncurried, so skip the slot lookup for the rest
        let mayTakeFunction =
            ownTypes
            |> List.exists (
                function
                | Any -> true
                | Arity arity -> arity > 1
            )

        let implemented =
            if not mayTakeFunction || not memb.IsOverrideOrExplicitInterfaceImplementation then
                Seq.empty
            else
                // FCS cannot report the slots of IL methods
                try
                    Seq.toList memb.ImplementedAbstractSignatures :> _ seq
                with :? System.NotSupportedException ->
                    Seq.empty

        let slots =
            implemented
            |> Seq.choose (fun s ->
                match s.DeclaringType with
                | DeclaredType(entRef, _) ->
                    com.TryGetEntity(entRef)
                    |> Option.bind (fun ent ->
                        ent.MembersFunctionsAndValues
                        |> Seq.tryFind (fun m ->
                            m.IsDispatchSlot
                            && (m.CompiledName = s.Name || m.DisplayName = s.Name)
                            // Overloads of a slot can share a name and arity, so their parameter types must match too
                            && (let slotTypes = paramTypes m

                                List.sameLength slotTypes ownTypes
                                && List.forall2 (typeEquals false) slotTypes ownTypes)
                        )
                    )
                | _ -> None
            )
            |> Seq.map flags
            |> Seq.toList

        (flags memb, slots) ||> List.fold (List.map2 (||))

    let tryCurriedParams (com: Compiler) (memberRef: MemberRef option) =
        match memberRef |> Option.bind com.TryGetMember with
        | Some memb ->
            let flags = curriedParams com memb

            if List.contains true flags then
                Some flags
            else
                None
        | None -> None

    // fickl: args marked [<Curried>] stay curried in the body, so they are applied one argument at a time
    let curryArgIdentsAndReplaceInBodyExcept (curried: bool list option) (args: Ident list) body =
        let keep =
            match curried with
            | Some flags ->
                let args = args |> List.filter (fun a -> not a.IsThisArgument)

                if List.sameLength args flags then
                    List.zip args flags |> List.filter snd |> List.map (fst >> _.Name) |> Set.ofList
                else
                    Set.empty
            | None -> Set.empty

        let replacements, args =
            ((Map.empty, []), args)
            ||> List.fold (fun (replacements, uncurriedArgs) arg ->
                match uncurryType' arg.Type with
                | _ when keep.Contains arg.Name -> replacements, arg :: uncurriedArgs
                | arity, uncurriedType when arity > 1 ->
                    Map.add arg.Name arity replacements, { arg with Type = uncurriedType } :: uncurriedArgs
                | _ -> replacements, arg :: uncurriedArgs
            )

        if Map.isEmpty replacements then
            List.rev args, body
        else
            List.rev args, curryIdentsInBody replacements body

    let curryArgIdentsAndReplaceInBody (args: Ident list) body =
        curryArgIdentsAndReplaceInBodyExcept None args body

    let uncurryExpr com arity expr =
        let matches arity arity2 =
            match arity with
            // TODO: check cases where arity <> arity2
            | Some arity -> arity = arity2
            // Remove currying for dynamic operations (no arity)
            | None -> true

        match expr, arity with
        | MaybeCasted(LambdaUncurriedAtCompileTime arity lambda), _ -> lambda
        | Extended(Curry(innerExpr, arity2), _), _
        | TypeCast(Extended(Curry(innerExpr, arity2), _), Any), _ when matches arity arity2 -> innerExpr
        | Get(Extended(Curry(innerExpr, arity2), _), OptionValue, t, r), _ when matches arity arity2 ->
            Get(innerExpr, OptionValue, t, r)
        | Value(NewOption(Some(Extended(Curry(innerExpr, arity2), _)), t, isStruct), r), _ when matches arity arity2 ->
            Value(NewOption(Some(innerExpr), t, isStruct), r)
        // User imports are uncurried even if they're typed as lambdas, see test "ofImport should inline properly"
        | Import({ Kind = UserImport _ }, _, _), _ -> expr
        | _, Some arity -> Replacements.Api.uncurryExprAtRuntime com arity expr
        | _, None -> expr

    let rec uncurryAnonRecordArg (com: Compiler) expectedFieldNames expectedGenArgs isStruct (expr: Expr) =
        let needsCurrying =
            expectedGenArgs
            |> List.exists (fun expectedGenArg ->
                // If the lambda returns a generic the actual arity may be higher than expected
                match uncurryType expectedGenArg with
                | MaybeOption(DelegateType(_, GenericParam _)) -> true
                | _ -> false
            )

        match expr.Type with
        | AnonymousRecordType(actualFieldNames, actualGenArgs, _) as argType when needsCurrying ->
            let binding, arg =
                match expr with
                | IdentExpr _ -> None, expr
                | arg ->
                    let ident = makeTypedIdent argType $"anonRec%d{com.IncrementCounter()}"

                    Some(ident, arg), IdentExpr ident

            let actualGenArgs = Seq.zip actualFieldNames actualGenArgs |> Map

            let values =
                expectedFieldNames
                |> Array.mapToList (fun fieldName ->
                    let actualType = Map.tryFind fieldName actualGenArgs |> Option.defaultValue Any

                    let value = getImmutableFieldWith None actualType arg fieldName

                    match actualType with
                    | Arity arity when arity > 1 -> Extended(Curry(value, arity), None)
                    | _ -> value
                )
                |> uncurryArgs com false expectedGenArgs

            let anonRec =
                NewAnonymousRecord(values, expectedFieldNames, expectedGenArgs, isStruct)
                |> makeValue None

            match binding with
            | Some(ident, value) -> Let(ident, value, anonRec)
            | None -> anonRec
        | _ -> expr

    and uncurryArgs com autoUncurrying argTypes args =
        uncurryArgsExcept com autoUncurrying (fun _ -> false) argTypes args

    // fickl: arguments at the indices where `keepCurried` holds are passed as they are
    and uncurryArgsExcept com autoUncurrying (keepCurried: int -> bool) argTypes args =
        let mapArgs f argTypes args =
            let rec mapArgsInner f i acc argTypes args =
                match argTypes, args with
                | head1 :: tail1, head2 :: tail2 ->
                    let x = f i head1 head2
                    mapArgsInner f (i + 1) (x :: acc) tail1 tail2
                | [], head2 :: tail2 when autoUncurrying ->
                    let x = f i Any head2
                    mapArgsInner f (i + 1) (x :: acc) [] tail2
                | [], args2 -> (List.rev acc) @ args2
                | _, [] -> List.rev acc

            mapArgsInner f 0 [] argTypes args

        (argTypes, args)
        ||> mapArgs (fun i expectedType arg ->
            match expectedType with
            | _ when keepCurried i -> arg

            | Any when autoUncurrying -> uncurryExpr com None arg

            | AnonymousRecordType(expectedFieldNames, expectedGenArgs, isStruct) ->
                uncurryAnonRecordArg com expectedFieldNames expectedGenArgs isStruct arg

            | Arity arity when arity > 1 -> uncurryExpr com (Some arity) arg

            | _ -> arg
        )

    let uncurryInnerFunctions (_: Compiler) e =
        let curryIdentInBody identName (args: Ident list) body =
            curryIdentsInBody (Map [ identName, List.length args ]) body

        match e with
        | Let(ident, NestedLambdaWithSameArity(args, fnBody, _), letBody) when
            List.isMultiple args && not ident.IsMutable
            ->
            let fnBody = curryIdentInBody ident.Name args fnBody
            let letBody = curryIdentInBody ident.Name args letBody

            Let({ ident with Type = uncurryType ident.Type }, Delegate(args, fnBody, None, Tags.empty), letBody)
        // Anonymous lambda immediately applied
        | CurriedApply(NestedLambdaWithSameArity(args, fnBody, Some name), argExprs, t, r) when
            List.isMultiple args && List.sameLength args argExprs
            ->
            let fnBody = curryIdentInBody name args fnBody

            let info = makeCallInfo None argExprs (args |> List.map (fun a -> a.Type))

            Delegate(args, fnBody, Some name, Tags.empty) |> makeCall r t info
        | e -> e

    let propagateCurryingThroughLets (_: Compiler) =
        function
        | Let(ident, value, body) when not ident.IsMutable ->
            let ident, value, arity =
                match value with
                | Extended(Curry(innerExpr, arity), _) -> ident, innerExpr, Some arity
                | Get(Extended(Curry(innerExpr, arity), _), OptionValue, t, r) ->
                    ident, Get(innerExpr, OptionValue, t, r), Some arity
                | Value(NewOption(Some(Extended(Curry(innerExpr, arity), _)), t, isStruct), r) ->
                    ident, Value(NewOption(Some(innerExpr), t, isStruct), r), Some arity
                | _ -> ident, value, None

            match arity with
            | None -> Let(ident, value, body)
            | Some arity ->
                let replacements = Map [ ident.Name, arity ]

                Let({ ident with Type = uncurryType ident.Type }, value, curryIdentsInBody replacements body)
        | e -> e

    let uncurryMemberArgs (com: Compiler) (m: MemberDecl) =
        let args, body =
            curryArgIdentsAndReplaceInBodyExcept (tryCurriedParams com (Some m.MemberRef)) m.Args m.Body

        { m with
            Args = args
            Body = body
        }

    [<return: Struct>]
    let (|GetField|_|) (com: Compiler) =
        function
        | Get(callee, kind, _, r) ->
            match kind with
            | FieldGet { FieldType = Some fieldType } -> ValueSome(callee, fieldType, r)
            | UnionField info ->
                let e = com.GetEntity(info.Entity)

                List.tryItem info.CaseIndex e.UnionCases
                |> Option.bind (fun c -> List.tryItem info.FieldIndex c.UnionCaseFields)
                |> Option.map (fun f -> callee, f.FieldType, r)
                |> ValueOption.ofOption
            | _ -> ValueNone
        | _ -> ValueNone

    // fickl: the record, class or union field a get reads
    let tryGetReadField (com: Compiler) e =
        match e with
        | Get(callee, FieldGet info, _, _) ->
            match callee.Type with
            | DeclaredType(entRef, _) ->
                com.TryGetEntity(entRef)
                |> Option.bind (fun ent -> ent.FSharpFields |> List.tryFind (fun f -> f.Name = info.Name))
            | _ -> None
        | Get(_, UnionField info, _, _) ->
            com.TryGetEntity(info.Entity)
            |> Option.bind (fun ent -> List.tryItem info.CaseIndex ent.UnionCases)
            |> Option.bind (fun case -> List.tryItem info.FieldIndex case.UnionCaseFields)
        | _ -> None

    // fickl: a field marked [<Curried>] holds its function curried, so reading it needs no currying back
    let isCurriedFieldGet (com: Compiler) e =
        tryGetReadField com e |> Option.exists FSharp2Fable.FsField.IsCurriedField

    let isGetterOrValueWithoutGenerics (memb: MemberFunctionOrValue) =
        memb.IsGetter || (memb.IsValue && List.isEmpty memb.GenericParameters)

    let curryReceivedArgs (com: Compiler) e =
        match e with
        // This parameter is an iterator payload, not a callback argument from an uncurried call.
        | Delegate(_, _, _, tags) when List.contains "fickl-iteration-body" tags -> e
        // Args passed to a lambda are not uncurried, as it's difficult to do it right, see #2657
        // | Lambda(arg, body, name)
        | Delegate(args, body, name, tags) ->
            let args, body = curryArgIdentsAndReplaceInBody args body
            Delegate(args, body, name, tags)

        // Uncurry getters for Rust
        | Call(Get(_callee, FieldGet _, _, _), info, _, r) when com.Options.Language = Rust ->
            match Option.bind com.TryGetMember info.MemberRef with
            | Some memb when isGetterOrValueWithoutGenerics memb ->
                match memb.ReturnParameter.Type with
                // It may happen the arity of the abstract signature is smaller than actual arity
                | Arity arity when arity > 1 -> Extended(Curry(e, arity), r)
                | _ -> e
            | _ -> e

        // Uncurry also values received from getters
        | GetField com (_callee, Arity arity, r) when arity > 1 && not (isCurriedFieldGet com e) ->
            Extended(Curry(e, arity), r)

        // Uncurry public mutable module values (compiled as atoms in JS/TS/Python).
        // These are accessed as a no-arg getter call tagged "value". The stored value
        // is always uncurried (uncurrySendingArgs converts it when passing to createAtom),
        // so the call site must use uncurried application too.
        | Call(IdentExpr { IsMutable = true }, callInfo, t, r) when
            callInfo.Args.IsEmpty && List.contains "value" callInfo.Tags
            ->
            let (Arity arity) = t

            if arity > 1 then
                Extended(Curry(e, arity), r)
            else
                e

        | ObjectExpr(members, t, baseCall) ->
            let members =
                members
                |> List.map (fun m ->
                    let args, body =
                        curryArgIdentsAndReplaceInBodyExcept (tryCurriedParams com (Some m.MemberRef)) m.Args m.Body

                    { m with
                        Args = args
                        Body = body
                    }
                )

            ObjectExpr(members, t, baseCall)

        | e -> e

    // fickl: whether the argument at an index goes to a parameter marked [<Curried>]
    let keepCurriedArg (com: Compiler) autoUncurrying (info: CallInfo) =
        let hasLambdaArg =
            autoUncurrying
            || info.SignatureArgTypes
               |> List.exists (
                   function
                   | Arity arity -> arity > 1
               )

        if hasLambdaArg then
            match tryCurriedParams com info.MemberRef with
            | Some flags -> fun i -> List.tryItem i flags |> Option.defaultValue false
            | None -> fun _ -> false
        else
            fun _ -> false

    let uncurrySendingArgs (com: Compiler) e =
        let nativeCallbackArgs memberRef args =
            match com.Options.Language, memberRef |> Option.bind com.TryGetMember with
            | (JavaScript | TypeScript), Some memb ->
                let parameters = memb.CurriedParameterGroups |> List.concat

                args
                |> List.mapi (fun i arg ->
                    let ordinary =
                        parameters
                        |> List.tryItem i
                        |> Option.exists (fun p ->
                            p.Attributes |> Seq.exists (fun a -> a.Entity.FullName = Atts.ficklJsFunction)
                        )

                    if ordinary then
                        match arg with
                        | MaybeCasted(Delegate(_, _, _, tags)) when List.contains "not-arrow" tags -> arg
                        | MaybeCasted(Delegate(args, body, name, tags)) ->
                            Delegate(args, body, name, "not-arrow" :: "fickl-js-function" :: tags)
                        | MaybeCasted(NestedLambda(args, body, name)) ->
                            Delegate(args, body, name, [ "not-arrow"; "fickl-js-function" ])
                        | _ ->
                            "JsFunction parameters require a literal lambda"
                            |> addErrorAndReturnNull com [] arg.Range
                    else
                        arg
                )
            | _ -> args

        let uncurryConsArgs args (fields: Field seq) =
            let fields = Seq.toList fields
            let argTypes = fields |> List.map (fun fi -> fi.FieldType)
            // fickl: fields marked [<Curried>] keep their function curried
            let curried = fields |> List.map FSharp2Fable.FsField.IsCurriedField

            uncurryArgsExcept com false (fun i -> List.tryItem i curried |> Option.defaultValue false) argTypes args

        match e with
        | Call(callee, info, t, r) ->
            let args =
                uncurryArgsExcept com false (keepCurriedArg com false info) info.SignatureArgTypes info.Args
                |> nativeCallbackArgs info.MemberRef

            let info = { info with Args = args }
            Call(callee, info, t, r)
        | Emit({ CallInfo = { Tags = tags } }, _, _) when
            List.contains "fickl-native-yield" tags
            || List.contains "fickl-generator-return" tags
            ->
            e
        | Emit({ CallInfo = callInfo } as emitInfo, t, r) ->
            let args =
                uncurryArgsExcept com true (keepCurriedArg com true callInfo) callInfo.SignatureArgTypes callInfo.Args
                |> nativeCallbackArgs callInfo.MemberRef

            Emit({ emitInfo with CallInfo = { callInfo with Args = args } }, t, r)
        // Uncurry also values in setters or new record/union/tuple
        | Value(NewRecord(args, ent, genArgs), r) ->
            let args =
                com.GetEntity(ent).FSharpFields
                |> Seq.filter (fun f -> not f.IsStatic)
                |> uncurryConsArgs args

            Value(NewRecord(args, ent, genArgs), r)
        | Value(NewAnonymousRecord(args, fieldNames, genArgs, isStruct), r) ->
            let args = uncurryArgs com false genArgs args
            Value(NewAnonymousRecord(args, fieldNames, genArgs, isStruct), r)
        | Value(NewUnion(args, tag, ent, genArgs), r) ->
            let uci = com.GetEntity(ent).UnionCases[tag]
            let args = uncurryConsArgs args uci.UnionCaseFields
            Value(NewUnion(args, tag, ent, genArgs), r)
        | Set(e, FieldSet(fieldName), t, value, r) ->
            // fickl: a field marked [<Curried>] is set to its function as it is
            let isCurried =
                match e.Type with
                | DeclaredType(entRef, _) ->
                    com.TryGetEntity(entRef)
                    |> Option.bind (fun ent -> ent.FSharpFields |> List.tryFind (fun f -> f.Name = fieldName))
                    |> Option.exists FSharp2Fable.FsField.IsCurriedField
                | _ -> false

            let value = uncurryArgsExcept com false (fun _ -> isCurried) [ t ] [ value ]
            Set(e, FieldSet(fieldName), t, List.head value, r)
        | ObjectExpr(members, t, baseCall) ->
            let members =
                members
                |> List.map (fun m ->
                    match m.Body.Type with
                    | Arity arity when arity > 1 ->
                        match com.TryGetMember(m.MemberRef) with
                        | Some memb when isGetterOrValueWithoutGenerics memb ->
                            match memb.ReturnParameter.Type with
                            // It may happen the arity of the abstract signature is smaller than actual arity
                            | Arity arity when arity > 1 -> { m with Body = uncurryExpr com (Some arity) m.Body }
                            | _ -> m
                        | _ -> m
                    | _ -> m
                )

            ObjectExpr(members, t, baseCall)
        | e -> e

    let rec uncurryApplications (com: Compiler) e =
        let uncurryApply r t applied args uncurriedArity =
            let argsLen = List.length args

            if uncurriedArity = argsLen then
                // This is already uncurried we don't need the signature arg types anymore,
                // just make a normal call
                let info = makeCallInfo None args []
                makeCall r t info applied
            elif uncurriedArity < argsLen then
                let appliedArgs, restArgs = List.splitAt uncurriedArity args
                let info = makeCallInfo None appliedArgs []

                let intermediateType =
                    match List.rev restArgs with
                    | [] -> Any
                    | arg :: args -> (LambdaType(arg.Type, t), args) ||> List.fold (fun t a -> LambdaType(a.Type, t))

                let applied = makeCall None intermediateType info applied
                CurriedApply(applied, restArgs, t, r)
            else
                Replacements.Api.partialApplyAtRuntime com t (uncurriedArity - argsLen) applied args

        match e with
        | Test(Extended(Curry(expr, _uncurriedArity), _), OptionTest isSome, r) ->
            let expr = visitFromOutsideIn (uncurryApplications com) expr
            Test(expr, OptionTest isSome, r) |> Some
        | NestedApply(applied, args, t, r) ->
            let applied = visitFromOutsideIn (uncurryApplications com) applied

            let args = args |> List.map (visitFromOutsideIn (uncurryApplications com))

            match applied with
            | Extended(Curry(applied, uncurriedArity), _) -> uncurryApply r t applied args uncurriedArity |> Some
            | Get(Extended(Curry(applied, uncurriedArity), _), OptionValue, t2, r2) ->
                uncurryApply r t (Get(applied, OptionValue, t2, r2)) args uncurriedArity |> Some
            | _ -> CurriedApply(applied, args, t, r) |> Some
        | _ -> None

open Transforms

// ATTENTION: Order of transforms matters
let getTransformations (_com: Compiler) =
    [ // First apply beta reduction
        fun com e -> visitFromInsideOut (bindingBetaReduction com) e
        fun com e -> visitFromOutsideIn (lambdaBetaReduction com) e
        // Make a new binding beta reduction pass after applying lambdas
        fun com e -> visitFromInsideOut (bindingBetaReduction com) e
        fun com e -> visitFromInsideOut (unwrapKeptBinding com) e
        fun com e -> visitFromInsideOut (operationReduction com) e
        // Then apply uncurry optimizations
        // Functions passed as arguments in calls (but NOT in curried applications) are being uncurried so we have to re-curry them
        // The next steps will uncurry them again if they're immediately applied or passed again as call arguments
        fun com e -> visitFromInsideOut (curryReceivedArgs com) e
        fun com e -> visitFromInsideOut (uncurryInnerFunctions com) e
        fun com e -> visitFromInsideOut (propagateCurryingThroughLets com) e
        fun com e -> visitFromInsideOut (uncurrySendingArgs com) e
        // uncurryApplications must come after uncurrySendingArgs as it erases argument type info
        fun com e -> visitFromOutsideIn (uncurryApplications com) e
    ]

let rec transformDeclaration transformations (com: Compiler) file decl =
    let transformExpr (com: Compiler) e =
        List.fold (fun e f -> f com e) e transformations

    let transformMemberBody com (m: MemberDecl) =
        { m with Body = transformExpr com m.Body }

    match decl with
    | ModuleDeclaration decl ->
        let members =
            decl.Members |> List.map (transformDeclaration transformations com file)

        { decl with Members = members } |> ModuleDeclaration

    | ActionDeclaration decl -> { decl with Body = transformExpr com decl.Body } |> ActionDeclaration

    | MemberDeclaration m ->
        m
        |> uncurryMemberArgs com
        |> transformMemberBody com
        |> fun m -> com.ApplyMemberDeclarationPlugin(file, m)
        |> MemberDeclaration

    | ClassDeclaration decl ->
        // (ent, ident, cons, baseCall, attachedMembers)
        let attachedMembers =
            decl.AttachedMembers
            |> List.map (fun m ->
                let uncurriedMember =
                    if m.IsMangled then
                        None
                    else
                        match m.Body.Type with
                        | Arity arity when arity > 1 ->
                            m.ImplementedSignatureRef
                            |> Option.bind (com.TryGetMember)
                            |> Option.bind (fun memb ->
                                if isGetterOrValueWithoutGenerics memb then
                                    match memb.ReturnParameter.Type with
                                    // It may happen the arity of the abstract signature is smaller than actual arity
                                    | Arity arity when arity > 1 ->
                                        Some { m with Body = uncurryExpr com (Some arity) m.Body }
                                    | _ -> None
                                else
                                    None
                            )
                        | _ -> None

                let m =
                    match uncurriedMember with
                    | Some m -> m
                    | None -> uncurryMemberArgs com m

                transformMemberBody com m
            )

        let cons, baseCall =
            match decl.Constructor, decl.BaseCall with
            | None, baseCall -> None, baseCall
            | Some cons, None -> uncurryMemberArgs com cons |> transformMemberBody com |> Some, None
            | Some cons, Some baseCall ->
                // In order to uncurry correctly the baseCall arguments,
                // we need to include it in the constructor body
                let args, body =
                    Sequential [ baseCall; cons.Body ] |> curryArgIdentsAndReplaceInBody cons.Args

                transformExpr com body
                |> function
                    | Sequential [ baseCall; body ] ->
                        Some
                            { cons with
                                Args = args
                                Body = body
                            },
                        Some baseCall
                    | body ->
                        Some
                            { cons with
                                Args = args
                                Body = body
                            },
                        None // Unexpected, raise error?

        { decl with
            Constructor = cons
            BaseCall = baseCall
            AttachedMembers = attachedMembers
        }
        |> ClassDeclaration

let transformFile (com: Compiler) (file: Fable.AST.Fable.File) =
    let transformations = getTransformations com

    let newDecls =
        List.map (transformDeclaration transformations com file) file.Declarations

    Fable.AST.Fable.File(newDecls, usedRootNames = file.UsedNamesInRootScope)
