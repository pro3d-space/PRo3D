namespace Aardvark.Opc

open System
open System.IO
open System.Text.Json
open Aardvark.UI
open Aardvark.Base

module Dialogs =

    let private parsePaths (json : string) : string list =
        try
            JsonSerializer.Deserialize<string[]>(json)
            |> Array.toList
            |> List.map Path.GetFullPath
        with e ->
            Log.warn "Could not parse dialog result: %s" e.Message
            []

    let onChooseFiles (chosen : string list -> 'msg) =
        let cb xs =
            match xs with
            | [ x ] when not (isNull x) -> chosen (parsePaths x)
            | _ -> chosen []
        onEvent "onchoose" [] cb

    let onChooseDirectory (id : Guid) (chosen : Guid * string -> 'msg) =
        let cb xs =
            match xs with
            | [ x ] when not (isNull x) ->
                match parsePaths x |> List.tryHead with
                | Some p -> chosen (id, p)
                | None -> chosen (id, String.Empty)
            | _ -> chosen (id, String.Empty)
        onEvent "onchoose" [] cb

    let jsSelectPathDialog =
        "top.aardvark.dialog.showOpenDialog({title: 'Select directory', properties: ['openDirectory']}).then(result => {aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

    let jsSelectPathDialogWithPath (startPath : string) =
        let startPath = startPath.Replace("\\", "\\\\")
        sprintf "top.aardvark.dialog.showOpenDialog({title: 'Select directory', defaultPath: '%s', properties: ['openDirectory']}).then(result => {aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});" startPath