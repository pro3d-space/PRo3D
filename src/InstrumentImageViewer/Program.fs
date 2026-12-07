open System

open Aardvark.Base
open Aardvark.Rendering
open Aardvark.Application.Slim
open Aardvark.UI
open Aardium
open Aardvark.UI
open Aardvark.UI.Giraffe

open Aardvark.Opc.App

[<EntryPoint; STAThread>]
let main argv = 
    Aardvark.Init()
    Aardium.Init()

    // media apps require a runtime, which serves as renderer for your render controls.
    // you can use OpenGL or VulkanApplication.
    let useVulkan = false

    let runtime, disposable =
        if useVulkan then
            let app = new Aardvark.Rendering.Vulkan.HeadlessVulkanApplication()
            app.Runtime :> IRuntime, app :> IDisposable
        else
            let app = new OpenGlApplication()
            app.Runtime :> IRuntime, app :> IDisposable
    use _ = disposable

    use instance =
        Aardvark.Opc.App.app runtime 
        |> App.start

    let port = 4321
    Server.startLocalhost port instance.CancellationToken [
        MutableApp.toWebPart runtime instance
        WebPart.ofType<Primitives.EmbeddedResources>
    ] |> ignore
    
    Aardium.run {
        title "PRo3D.ImageMapping Tool"
        width 1024
        height 768
        debug true
        url "http://localhost:4321/"
    }



    0