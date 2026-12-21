#!/usr/bin/env -S dotnet fsi --

#r "nuget: Fun.Build, 1.2.0"
#r "nuget: Ionide.KeepAChangelog, 0.2.0"

open System
open System.IO
open Fun.Build
open Ionide.KeepAChangelog
open Ionide.KeepAChangelog.Domain
open SemVersion

let (</>) (a: string) (b: string) = Path.Combine(a, b)

let root = __SOURCE_DIRECTORY__

// --------------------------------------------------------------------------------------
// Release
// --------------------------------------------------------------------------------------

/// Whether this run was asked not to publish anything: `-p Release --dry-run`.
let isDryRun = fsi.CommandLineArgs |> Array.contains "--dry-run"

type Release =
    {
        /// As written in CHANGELOG.md, prerelease suffix included.
        Version: string
        IsPrerelease: bool
        /// The entry's sections as markdown: the package release notes and the GitHub release body.
        Notes: string
    }

/// The newest released entry of CHANGELOG.md.
///
/// The projects read the same file through Ionide.KeepAChangelog.Tasks, which sets their Version
/// and PackageReleaseNotes. This copy is for the GitHub release. An `[Unreleased]` section on
/// top is skipped, so merging work under it changes nothing until it moves under a versioned
/// heading.
let release: Release =
    match Parser.parseChangeLog (FileInfo(root </> "CHANGELOG.md")) with
    | Error error -> failwith $"CHANGELOG.md could not be parsed: %A{error}"
    | Ok changelog ->
        match changelog.Releases with
        | [] -> failwith "CHANGELOG.md has no release entry."
        | (version: SemanticVersion, _date, data) :: _ ->
            let notes =
                match data with
                | None -> failwith $"The %O{version} entry of CHANGELOG.md has no sections."
                | Some data ->
                    [
                        "Added", data.Added
                        "Changed", data.Changed
                        "Deprecated", data.Deprecated
                        "Removed", data.Removed
                        "Fixed", data.Fixed
                        "Security", data.Security
                        yield! Map.toList data.Custom
                    ]
                    |> List.choose (fun (header: string, body: string) ->
                        if String.IsNullOrWhiteSpace body then
                            None
                        else
                            Some $"### %s{header}\n%s{body.Trim()}")
                    |> String.concat "\n\n"

            {
                Version = string<SemanticVersion> version
                IsPrerelease = not (String.IsNullOrEmpty version.Prerelease)
                Notes = notes
            }

// --------------------------------------------------------------------------------------
// Helpers
// --------------------------------------------------------------------------------------

/// Start a process with an explicit argument list rather than a command line, so an argument
/// that contains a space or a newline survives instead of being re-split by a shell.
let exec (fileName: string) (arguments: string list) =
    async {
        let startInfo =
            Diagnostics.ProcessStartInfo(fileName, UseShellExecute = false, WorkingDirectory = root)

        for argument in arguments do
            startInfo.ArgumentList.Add argument

        use proc = Diagnostics.Process.Start startInfo
        do! proc.WaitForExitAsync() |> Async.AwaitTask
        return proc.ExitCode
    }

/// `exec`, with standard output captured rather than inherited.
let execCaptured (fileName: string) (arguments: string list) =
    async {
        let startInfo =
            Diagnostics.ProcessStartInfo(fileName, UseShellExecute = false, WorkingDirectory = root, RedirectStandardOutput = true)

        for argument in arguments do
            startInfo.ArgumentList.Add argument

        use proc = Diagnostics.Process.Start startInfo
        let! output = proc.StandardOutput.ReadToEndAsync() |> Async.AwaitTask
        do! proc.WaitForExitAsync() |> Async.AwaitTask
        return proc.ExitCode, output
    }

let cleanDirs (dirs: string list) =
    async {
        for dir in dirs do
            if Directory.Exists dir then
                Directory.Delete(dir, true)

        return 0
    }

let deleteFiles (files: string list) =
    async {
        for file in files do
            let path = root </> file

            if File.Exists path then
                File.Delete path

        return 0
    }

// --------------------------------------------------------------------------------------
// Build
// --------------------------------------------------------------------------------------

let targetFramework = "net10.0"

/// Sources fslex and fsyacc regenerate. They are deleted first so that a stale copy can never
/// be what gets compiled into the tools that are about to regenerate it. FsLexYacc.fsproj packs
/// them from these same paths, so keep the two in step.
let generatedSources =
    [
        "src/FsLex.Core/obj/Release/netstandard2.0/fslexlex.fs"
        "src/FsLex.Core/obj/Release/netstandard2.0/fslexpars.fs"
        "src/FsLex.Core/obj/Release/netstandard2.0/fslexpars.fsi"
        "src/FsYacc.Core/obj/Release/netstandard2.0/fsyacclex.fs"
        "src/FsYacc.Core/obj/Release/netstandard2.0/fsyaccpars.fs"
        "src/FsYacc.Core/obj/Release/netstandard2.0/fsyaccpars.fsi"
    ]

/// JsonLexAndYaccExample is not listed: it uses the default output to the intermediate folder, so
/// its generated sources live under obj and go away with `dotnet clean`. LexAndYaccMiniProject
/// opts out with FsLexYaccOutputToIntermediate=false.
let generatedTestSources =
    [
        "tests/LexAndYaccMiniProject/Lexer.fs"
        "tests/LexAndYaccMiniProject/Parser.fs"
        "tests/LexAndYaccMiniProject/Parser.fsi"
    ]

let buildTools =
    async {
        let! _ = deleteFiles generatedSources

        let mutable exitCode = 0

        for project in [ "src/FsLex/fslex.fsproj"; "src/FsYacc/fsyacc.fsproj" ] do
            if exitCode = 0 then
                let! code =
                    exec "dotnet" [ "publish"; project; "-c"; "Release"; "/v:n"; "-f"; targetFramework ]

                exitCode <- code

        return exitCode
    }

/// The runtime, plus the two sample projects that exercise the freshly published tools.
let buildLibraries =
    async {
        let! _ = deleteFiles generatedTestSources

        let mutable exitCode = 0

        for project in
            [
                "src/FsLexYacc.Runtime/FsLexYacc.Runtime.fsproj"
                "tests/JsonLexAndYaccExample/JsonLexAndYaccExample.fsproj"
                "tests/LexAndYaccMiniProject/LexAndYaccMiniProject.fsproj"
            ] do
            if exitCode = 0 then
                let! code = exec "dotnet" [ "build"; project; "-c"; "Release"; "/v:n" ]
                exitCode <- code

        return exitCode
    }

// --------------------------------------------------------------------------------------
// Packaging
// --------------------------------------------------------------------------------------

let pack =
    async {
        // The per-project packages. Their version and release notes come from CHANGELOG.md
        // through Ionide.KeepAChangelog.Tasks, see src/Directory.Build.props.
        let! projectPackages =
            exec "dotnet" [ "pack"; "FsLexYacc.slnx"; "-c"; "Release"; "-o"; "bin" ]

        if projectPackages <> 0 then
            return projectPackages
        else
            // The FsLexYacc meta-package. It stays out of the solution because it ships the
            // tools BuildTools published rather than a library of its own, so it can only be
            // packed once that publish output is on disk.
            return! exec "dotnet" [ "pack"; "src/FsLexYacc/FsLexYacc.fsproj"; "-c"; "Release"; "-o"; "bin" ]
    }

/// Run fslex.fsx and fsyacc.fsx out of the package that was just made, on a sample grammar.
///
/// No project compiles them, and the files they load only sit together inside the package, so
/// nothing else notices when a rename or a new source file breaks them. They are run rather than
/// type checked, because reading their arguments is part of what can break.
let checkPackagedScripts =
    async {
        let folder = root </> "temp" </> "packaged-scripts"
        let! _ = cleanDirs [ folder ]

        let package = root </> "bin" </> $"FsLexYacc.%s{release.Version}.nupkg"
        Compression.ZipFile.ExtractToDirectory(package, folder)

        let mutable exitCode = 0

        for tool, grammar in [ "fslex", "Lexer.fsl"; "fsyacc", "Parser.fsy" ] do
            if exitCode = 0 then
                let output = folder </> Path.ChangeExtension(grammar, ".fs")

                let! code =
                    exec
                        "dotnet"
                        [
                            "fsi"
                            folder </> "src" </> tool </> $"%s{tool}.fsx"
                            root </> "tests" </> "JsonLexAndYaccExample" </> grammar
                            "-o"
                            output
                        ]

                if code = 0 && not (File.Exists output) then
                    failwith $"%s{tool}.fsx did not write %s{output}."

                exitCode <- code

        return exitCode
    }

/// Push the packages to NuGet, then create the matching GitHub release.
///
/// Every push to master runs this, so it is gated on the GitHub release: a version that has one
/// is done, and the run changes nothing. The NuGet push skips a version that is already there,
/// so a release that was pushed by hand still gets its GitHub release.
let publish (ctx: Internal.StageContext) =
    async {
        let tag = $"v%s{release.Version}"

        match! ctx.RunCommandCaptureOutput $"gh release view %s{tag} --json tagName" with
        | Ok _ ->
            printfn $"Release %s{tag} already exists on GitHub, nothing to do."
            return 0
        | Error _ ->

            let packages = Directory.GetFiles(root </> "bin", $"*.%s{release.Version}.nupkg")

            if Array.isEmpty packages then
                failwith $"No packages for %s{release.Version} in bin. Did the NuGet stage run?"

            let nugetLinks =
                packages
                |> Array.map (fun package ->
                    let id = Path.GetFileName(package).Replace($".%s{release.Version}.nupkg", "")

                    $"* [%s{id}](https://www.nuget.org/packages/%s{id}/%s{release.Version})")
                |> String.concat "\n"

            let notes = $"%s{release.Notes}\n\n### NuGet\n%s{nugetLinks}\n"

            if isDryRun then
                printfn $"[dry-run] Would push %d{packages.Length} packages and create release %s{tag}:"
                printfn "---\n%s\n---" notes
                return 0
            else

                let key = Environment.GetEnvironmentVariable "NUGET_KEY"

                for package in packages do
                    match!
                        ctx.RunSensitiveCommand
                            $"dotnet nuget push \"{package}\" --api-key {key} --source https://api.nuget.org/v3/index.json --skip-duplicate"
                    with
                    | Ok() -> ()
                    | Error _ -> failwith $"Pushing %s{Path.GetFileName package} failed."

                let notesFile = Path.GetTempFileName()
                File.WriteAllText(notesFile, notes)
                let files = packages |> Array.map (sprintf "\"%s\"") |> String.concat " "
                let prerelease = if release.IsPrerelease then "--prerelease" else ""

                let! result =
                    ctx.RunCommand $"gh release create %s{tag} %s{files} --title %s{tag} --notes-file \"%s{notesFile}\" %s{prerelease}"

                File.Delete notesFile

                match result with
                | Ok() -> return 0
                | Error _ -> return failwith $"Creating the GitHub release %s{tag} failed."
    }

// --------------------------------------------------------------------------------------
// Analyzers
// --------------------------------------------------------------------------------------

/// Every project in the solution. Reading the solution rather than globbing keeps the fixtures
/// under tests/fsyacc out, which are inputs to OldFsYaccTests.fsx rather than code of their own.
let projectsToAnalyze: string list =
    File.ReadAllLines(root </> "FsLexYacc.slnx")
    |> Array.choose (fun line ->
        let m = Text.RegularExpressions.Regex.Match(line, "<Project Path=\"([^\"]+)\"")
        if m.Success then Some m.Groups.[1].Value else None)
    |> Array.toList

/// The scripts the analyzers run over. No project compiles them.
let scriptsToAnalyze: string list =
    [ "build.fsx"; "tests/fsyacc/OldFsYaccTests.fsx" ]

/// Where NuGet restored the analyzer packages to. MSBuild is asked rather than told, so that
/// their versions live in Directory.Packages.props alone, see Directory.Build.props.
let analyzerPaths =
    async {
        let! exitCode, output =
            execCaptured
                "dotnet"
                [
                    "msbuild"
                    "src/FsLexYacc.Runtime/FsLexYacc.Runtime.fsproj"
                    "-getProperty:PkgIonide_Analyzers"
                    "-getProperty:PkgG-Research_FSharp_Analyzers"
                ]

        if exitCode <> 0 then
            failwith "MSBuild could not be asked where the analyzer packages are."

        use document = Text.Json.JsonDocument.Parse output

        return
            [
                for property in document.RootElement.GetProperty("Properties").EnumerateObject() do
                    let path = property.Value.GetString()

                    if String.IsNullOrWhiteSpace path then
                        failwith $"MSBuild has no value for %s{property.Name}. Did the restore stage run?"

                    path </> "analyzers" </> "dotnet" </> "fs"
            ]
    }

let analysisReport = root </> "analysis.sarif"

/// One run over every project and script, so a single SARIF covers the repository.
///
/// The tool only exits non-zero for error-severity findings, so a run full of warnings still
/// passes; the findings are read from the report, or from the Code Scanning tab in CI.
let analyze =
    async {
        let! _ = deleteFiles [ "analysis.sarif" ]
        let! analyzerPaths = analyzerPaths

        return!
            exec
                "dotnet"
                [
                    "fsharp-analyzers"
                    for path in analyzerPaths do
                        "--analyzers-path"
                        path
                    for project in projectsToAnalyze do
                        "--project"
                        root </> project
                    for script in scriptsToAnalyze do
                        "--script"
                        root </> script
                    // Not ours to fix: what fslex and fsyacc generate, the AssemblyInfo the SDK
                    // generates, the test SDK entry point, and the scripts NuGet writes per
                    // `#r "nuget: ..."`.
                    "--exclude-files"
                    // Globs, because the tool matches these against absolute paths.
                    for generated in generatedSources @ generatedTestSources do
                        "**/" + Path.GetFileName generated
                    "**/*.AssemblyInfo.fs"
                    "**/Microsoft.NET.Test.Sdk.Program.fs"
                    "**/.packagemanagement/**"
                    "--configuration"
                    "Release"
                    // With a trailing separator, or the tool reads the last segment as a file name
                    // and reports every path as "FsLexYacc/...", which GitHub cannot link.
                    "--code-root"
                    root + Path.DirectorySeparatorChar.ToString()
                    "--report"
                    analysisReport
                ]
    }

// --------------------------------------------------------------------------------------
// Pipelines
// --------------------------------------------------------------------------------------

let restore =
    stage "Restore" {
        run "dotnet tool restore"
        run "dotnet restore"
    }

pipeline "Build" {
    workingDir root
    restore
    stage "Clean" { run (cleanDirs [ "bin"; "temp" ]) }
    stage "CheckFormat" { run "dotnet fantomas check ." }
    stage "BuildTools" { run buildTools }
    stage "BuildLibraries" { run buildLibraries }
    stage "CheckExampleScript" { run "dotnet fsi tests/JsonLexAndYaccExample/Script.fsx" }
    stage "UnitTests" { run "dotnet test ." }
    stage "OldFsYaccTests" { run "dotnet fsi tests/fsyacc/OldFsYaccTests.fsx" }
    // Only Release publishes, but packing here lets a pull request catch a broken package.
    stage "NuGet" { run pack }
    stage "CheckPackagedScripts" { run checkPackagedScripts }
    runIfOnlySpecified false
}

pipeline "Release" {
    workingDir root
    restore
    stage "Clean" { run (cleanDirs [ "bin"; "temp" ]) }
    stage "CheckFormat" { run "dotnet fantomas check ." }
    stage "BuildTools" { run buildTools }
    stage "BuildLibraries" { run buildLibraries }
    stage "CheckExampleScript" { run "dotnet fsi tests/JsonLexAndYaccExample/Script.fsx" }
    stage "UnitTests" { run "dotnet test ." }
    stage "OldFsYaccTests" { run "dotnet fsi tests/fsyacc/OldFsYaccTests.fsx" }
    stage "NuGet" { run pack }
    stage "CheckPackagedScripts" { run checkPackagedScripts }
    stage "Publish" { run publish }
    runIfOnlySpecified true
}

pipeline "Docs" {
    workingDir root
    restore
    stage "CleanDocs" { run (cleanDirs [ "output"; ".fsdocs" ]) }
    stage "BuildTools" { run buildTools }
    stage "BuildLibraries" { run buildLibraries }
    stage "GenerateDocs" { run "dotnet fsdocs build --eval" }
    runIfOnlySpecified true
}

// The generated sources have to exist before a project can be type checked, so the tools and
// libraries are built first, the same way the Build pipeline does.
pipeline "Analyze" {
    workingDir root
    restore
    stage "BuildTools" { run buildTools }
    stage "BuildLibraries" { run buildLibraries }
    stage "Analyze" { run analyze }
    runIfOnlySpecified true
}

tryPrintPipelineCommandHelp ()
