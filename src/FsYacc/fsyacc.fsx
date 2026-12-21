#load "Lexing.fsi" "Lexing.fs" "Parsing.fsi" "Parsing.fs" "Arg.fsi" "Arg.fs" "fsyaccast.fs" "fsyaccpars.fs" "fsyacclex.fs" "fsyaccdriver.fs" "fsyacc.fs"

let v = FsLexYacc.FsYacc.Program.result
