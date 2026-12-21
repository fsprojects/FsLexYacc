// Play with the parser in F# Interactive. Build the repository first: dotnet fsi build.fsx
#r "bin/Release/net10.0/FsLexYacc.Runtime.dll"
#r "bin/Release/net10.0/JsonLexAndYaccExample.dll"

open FSharp.Text.Lexing
open JsonParsing
open System.IO

let parse json = 
    let lexbuf = LexBuffer<char>.FromString json
    let res = Parser.start Lexer.read lexbuf
    res

let printParsed (result: JsonValue option) =
    match result with
    | Some value -> printfn "%s" (JsonValue.print value)
    | None -> failwith "expected a parse result"

//a few parsing tests with simple and complex json
let simpleJson = "{\"f\" : 1, \"x\" : 1}"
simpleJson |> parse |> printParsed


let simpleJson2 = @"{
          ""title"": ""Cities"",
          ""cities"": [
            { ""name"": ""Chicago"",  ""zips"": [60601,60600] },
            { ""name"": ""New York"", ""zips"": [10001] } 
          ]
        }"
simpleJson2 |> parse |> printParsed


let complexJson = File.ReadAllText (Path.Combine(__SOURCE_DIRECTORY__,"randomComplexTestsJson.json"))
complexJson |> parse |> ignore


//test lexing error 
let lexingError =
    try
        "{\"f\" ;" |> parse |> ignore
        None
    with e ->
        Some e.Message

match lexingError with
| Some message when message.StartsWith "SyntaxError" -> printfn "Error is expected here: \n %s" message
| other -> failwith $"expected a lexing error, got %A{other}"
