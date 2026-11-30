open System
open System.IO
open System.Diagnostics
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text

let file = Path.GetFullPath "Document.fs"
let project = Path.GetFullPath "Document.fsproj"

let document version invalid =
    [|
        yield "module Document"
        for i in 0..199 do
            let body =
                if i <> 100 then
                    string i
                elif invalid then
                    "missingBenchmarkSymbol"
                else
                    string version

            yield sprintf "let f%d (x: int) = x + %s" i body
    |]
    |> String.concat "\n"

let initial = document 0 false
File.WriteAllText(file, initial)

let runtime =
    System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()

let references =
    (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") :?> string).Split(Path.PathSeparator)
    |> Array.filter (fun path ->
        (Path.GetDirectoryName(path) = Path.TrimEndingDirectorySeparator(runtime))
        || Path.GetFileName(path) = "FSharp.Core.dll"
    )
    |> Array.distinctBy Path.GetFileName
    |> Array.map (sprintf "-r:%s")

let flags =
    Array.append [| "--target:library"; "--noframework"; "--targetprofile:netcore" |] references

#if RANVIER
open Rfs.Projects
open Rfs.Checker

let spec: ProjectSpec =
    {
        ProjectFile = project
        SourceFiles = [ file ]
        OtherOptions = List.ofArray flags
        ReferencedProjects = []
        ReferencedFrameworks = []
        TargetFramework = "net10.0"
        GeneratedFiles = []
        Items = []
    }

let host = GraphHost.Start "benchmark"
let graph = ProjectGraph.Create(host, spec).Result

let check version source =
    if version > 0 then
        graph.SetText(file, source) |> ignore

    graph.Diagnostics(file).Result |> Seq.map (fun d -> d.Message) |> Seq.toArray
#else
let checker = FSharpChecker.Create()

let options =
    { checker.GetProjectOptionsFromCommandLineArgs(project, flags) with SourceFiles = [| file |] }

let check version source =
    match
        checker.ParseAndCheckFileInProject(file, version, SourceText.ofString source, options)
        |> Async.RunSynchronously
        |> snd
    with
    | FSharpCheckFileAnswer.Succeeded result -> result.Diagnostics |> Array.map (fun d -> d.Message)
    | _ -> failwith "File check aborted"
#endif

let run version invalid timed =
    let source = document version invalid
    File.WriteAllText(file, source)
    let before = GC.GetTotalAllocatedBytes(true)
    let timer = Stopwatch.StartNew()
    let diagnostics = check version source
    let elapsed = timer.Elapsed.TotalMilliseconds
    let bytes = GC.GetTotalAllocatedBytes(true) - before

    if invalid then
        if not (diagnostics |> Array.exists (fun msg -> msg.Contains("missingBenchmarkSymbol"))) then
            failwithf "Stale diagnostics: %A" diagnostics
    elif Array.isEmpty diagnostics |> not then
        failwithf "Unexpected diagnostics: %A" diagnostics

    if timed then
        printfn "edit,%.3f,%d" elapsed bytes

run 0 false false
#if RANVIER
graph.Promote(file)

let promotionTimeout =
    new Threading.CancellationTokenSource(TimeSpan.FromSeconds 30.0)

if
    string (graph.WhenPromoted(file, promotionTimeout.Token).Result)
    <> "Declarations"
then
    failwith "Declaration mode unavailable"
#endif
run 1 true false
run 2 false false

for version in 3..22 do
    run version false true
