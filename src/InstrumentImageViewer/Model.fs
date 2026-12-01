namespace Model

open Adaptify.FSharp.Core
open Adaptify

[<ModelType>]
type Model = { 
    currentImage : Option<string> 
    count : int
}

type Action =
    | Increment
    | Decrement