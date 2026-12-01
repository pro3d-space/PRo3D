namespace InstrumentImageViewer

open Aardvark.Base
open Aardvark.Rendering
open Aardvark.SceneGraph
open Aardvark.UI
open Aardvark.UI.Primitives
open FSharp.Data.Adaptive

open Model

module App =

    let initial = { currentImage = None; count = 0 }

    let view (m : AdaptiveModel) : DomNode<Action> = 
        div [] [
            button [onClick (fun _ -> Decrement)] [text "Incre"]
            button [onClick (fun _ -> Increment)] [text "Decr"]
            br []

            Incremental.text (m.count |> AVal.map string)
        ]

    let update (m : Model) (msg : Action) : Model = 
        match msg with
        | Increment -> { m with count = m.count + 1 }
        | Decrement -> { m with count = m.count - 1 }

    let app () : App<Model, AdaptiveModel, Action> =
        {
            initial = initial
            update = update
            unpersist = Unpersist.instance
            threads = fun _ -> ThreadPool.empty
            view = view
        }