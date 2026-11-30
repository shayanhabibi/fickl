open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.SourceCodeServices

let directory = Path.GetFullPath "input"
Directory.CreateDirectory directory |> ignore

let files =
    Array.init 64 (fun index -> Path.Combine(directory, sprintf "File%02d.fs" index))

let writeFile index version =
    let dependency =
        if index = 0 then
            "x"
        else
            sprintf "File%02d.f20 x" (index - 1)

    let lines =
        [|
            yield sprintf "module File%02d" index
            for n in 1..20 do
                yield sprintf "let f%d (x:int) = %s + %d" n dependency (n + version)
        |]

    File.WriteAllLines(files[index], lines)

files |> Array.iteri (fun index _ -> writeFile index 0)

let references =
    (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") :?> string).Split(Path.PathSeparator)
    |> Array.distinctBy Path.GetFileName
    |> Array.map (sprintf "-r:%s")

let options =
    let args =
        Array.concat
            [
                [| "--target:library"; "--noframework"; "--targetprofile:netcore" |]
                references
                files
            ]

    FSharpChecker
        .Create(keepAssemblyContents = true)
        .GetProjectOptionsFromCommandLineArgs(Path.Combine(directory, "Input.fsproj"), args)

let checker = InteractiveChecker.Create(options)
let versions = Dictionary<string, int>()

for file in files do
    versions[file] <- 0

let read file =
    versions[file], lazy (File.ReadAllText file)

let check workload =
    let allocatedBefore = GC.GetTotalAllocatedBytes true
    let timer = Stopwatch.StartNew()

    let result =
        checker.ParseAndCheckProject(options.ProjectFileName, files, read, lastFile = Array.last files)
        |> Async.RunSynchronously

    let errors =
        result.Diagnostics
        |> Array.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)

    if errors.Length > 0 then
        failwithf "%A" errors[0]

    printfn "%s,%d,%d" workload timer.ElapsedMilliseconds (GC.GetTotalAllocatedBytes(true) - allocatedBefore)

check "cold"

for version in 1..6 do
    for index in [ files.Length - 1; 0 ] do
        writeFile index version
        versions[files[index]] <- version

        check (
            if index = 0 then
                "root"
            else
                "leaf"
        )

for version in 7..12 do
    writeFile 0 version
    File.AppendAllText(files[0], sprintf "let added%d = %d\n" version version)
    versions[files[0]] <- version
    check "signature"
