; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md
; BW0015 was in an earlier design of the complex payload members and never shipped. The ID stays unused.

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
BW0011  | BackWave | Error    | System.Text.Json attribute on a delegated payload member
BW0012  | BackWave | Error    | Type is listed in more than one JsonSerializerContext
BW0013  | BackWave | Error    | JsonSerializerContext listing cannot serve the generated codec
BW0014  | BackWave | Error    | Generic [Job] type
BW0016  | BackWave | Error    | [JsonConverter] on a [Job] payload with delegated members
BW0017  | BackWave | Error    | Type the job codec needs is not listed in any JsonSerializerContext
BW0018  | BackWave | Warning  | System.Text.Json attribute on a scalar payload member
BW0019  | BackWave | Warning  | [JsonConverter] on a [Job] payload with only scalar members
BW0020  | BackWave | Error    | Invalid [Agent] class
BW0021  | BackWave | Error    | An agent needs exactly one start node
BW0022  | BackWave | Error    | Invalid [AgentNode] method or reserved member name
BW0023  | BackWave | Error    | [AgentNode] outside an [Agent] class
BW0024  | BackWave | Error    | Invalid [AgentSignal] record
BW0025  | BackWave | Warning  | Two [AgentSignal] records share a signal name
BW0026  | BackWave | Error    | Invalid [Effect] record
BW0027  | BackWave | Error    | A route captures nothing
BW0028  | BackWave | Error    | A route reads no source of change
BW0029  | BackWave | Error    | A route writes nothing
BW0030  | BackWave | Error    | A route blocks on nothing
BW0031  | BackWave | Error    | A route calls only code that the analyzer can see is pure
