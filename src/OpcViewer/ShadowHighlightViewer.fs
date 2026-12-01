namespace Aardvark.Opc

open System
open System.IO

open Aardvark.Base
open Aardvark.Rendering
open Aardvark.SceneGraph
open Aardvark.Application
open Aardvark.Application.Slim
open Aardvark.Data.Opc
open Aardvark.GeoSpatial.Opc
open Aardvark.GeoSpatial.Opc.Load

open Adaptify
open FSharp.Data.Adaptive
open MBrace.FsPickler

open PRo3D.Core

type Midtone =
    {
        low : float32
        mid : float32
        high : float32
    }

module Midtone =
    let init : Midtone =
        let low, high = 84.0f / 255.0f, 168.0f / 255.0f
        { low = low; mid = (low + high) * 0.5f; high = high }

/// Used for both the shadow and the highlight side.
type ToneAdjustment =
    {
        amount : float32
        tone   : float32
        radius : float32
    }

module ToneAdjustment =
    let init = { amount = 0.0f; tone = 0.2f; radius = 0.2f }

type BlackWhiteClip =
    {
        blackClipPercentile : float32
        whiteClipPercentile : float32
    }

/// Results of the CPU pass. Only replaced when the recompute key is pressed;
/// the GPU passes read them as uniforms every frame.
type CpuResults =
    {
        blackPoint : float32
        whitePoint : float32
    }

module CpuResults =
    let init = { blackPoint = 0.0f; whitePoint = 1.0f }

    /// Luminance values at the given lower/upper percentiles (in percent) of the opaque pixels.
    let computeClipPoints (img : PixImage<byte>) (blackPct : float32) (whitePct : float32) : CpuResults =
        let hist = Array.zeroCreate<int64> 256
        let r = img.GetChannel 0L
        let g = img.GetChannel 1L
        let b = img.GetChannel 2L
        let a = img.GetChannel 3L
        let size = img.SizeL
        for y in 0L .. size.Y - 1L do
            for x in 0L .. size.X - 1L do
                if a.[x, y] > 0uy then
                    let l = 0.2126 * float r.[x, y] + 0.7152 * float g.[x, y] + 0.0722 * float b.[x, y]
                    let bin = int (l + 0.5) |> max 0 |> min 255
                    hist.[bin] <- hist.[bin] + 1L

        let total = Array.sum hist
        if total = 0L then init
        else
            let blackCount = int64 (float total * float blackPct / 100.0)
            let whiteCount = int64 (float total * float whitePct / 100.0)

            let mutable acc = 0L
            let mutable lo = 0
            while lo < 255 && acc + hist.[lo] <= blackCount do
                acc <- acc + hist.[lo]
                lo <- lo + 1

            acc <- 0L
            let mutable hi = 255
            while hi > lo + 1 && acc + hist.[hi] <= whiteCount do
                acc <- acc + hist.[hi]
                hi <- hi - 1

            { blackPoint = float32 lo / 255.0f; whitePoint = float32 hi / 255.0f }

type ShadowsHighlightsAdjustmentsRenderSettings =
    {
        highlightAdjustments : ToneAdjustment
        shadowAdjustments : ToneAdjustment
        blackWhiteClip : BlackWhiteClip
    }

[<AutoOpen>]
module ShadowHighlightShader =

    open Aardvark.Rendering.Effects
    
    open FShade

    
    let rgbCompositeSampler =
        sampler2d {
            texture uniform?RgbCompositeTexture
            filter Filter.MinMagMipLinear
            addressU WrapMode.Clamp
            addressV WrapMode.Clamp
        }

    let shadowsHighlightsMaskSampler =
        sampler2d {
            texture uniform?ShadowsHighlightsMaskTexture
            filter Filter.MinMagMipLinear
            addressU WrapMode.Clamp
            addressV WrapMode.Clamp
        }

    let sceneColorMS =
        sampler2dMS {
            texture uniform?SceneColor
            filter Filter.MinMagPoint
        }  
   

    type UniformScope with
        member x.Brightness : float32 = uniform?Brightness
        member x.Saturation : float32 = uniform?Saturation
        
        member x.HighlightAmount : float32 = uniform?HighlightAmount
        member x.HighlightTone : float32 = uniform?HighlightTone
        member x.HighlightRadius : float32 = uniform?HighlightRadius
        member x.ShadowAmount : float32 = uniform?ShadowAmount
        member x.ShadowTone : float32 = uniform?ShadowTone
        member x.ShadowRadius : float32  = uniform?ShadowRadius
        
        member x.BlurDirection : V2f = uniform?BlurDirection
        member x.BlurTextureSize : V2f = uniform?BlurTextureSize
        member x.BlurShadowRadius : float32 = uniform?BlurShadowRadius
        member x.BlurHighlightRadius : float32 = uniform?BlurHighlightRadius

        member x.MidtoneContrastAdjustment : float32 = uniform?MidtoneContrastAdjustment
        member x.Midpoint : float32 = uniform?Midpoint
        member x.MidtoneLow : float32 = uniform?MidtoneLow
        member x.MidtoneHigh : float32 = uniform?MidtoneHigh

        member x.SceneSize : V2i = uniform?SceneSize
        member x.SceneSamples : int = uniform?SceneSamples

        member x.BlackPoint : float32 = uniform?BlackPoint
        member x.WhitePoint : float32 = uniform?WhitePoint
        
    let resolveScene (v : Vertex) = 
        fragment {
            let size = uniform.SceneSize
            //convert to pixel position cause ms does not do that
            let p = V2i(v.tc * V2f size)
            //clamp to valid range
            let px = V2i(max 0 (min (size.X - 1) p.X), max 0 (min (size.Y - 1) p.Y))

            let mutable sum = V4f.Zero
            for i in 0 .. uniform.SceneSamples - 1 do
                sum <- sum + sceneColorMS.Read(px, i)

            return sum / float32 uniform.SceneSamples
        }

    let boxBlur (v : Vertex) =
        fragment {
            let size = V2f(max 1.0f uniform.BlurTextureSize.X, max 1.0f uniform.BlurTextureSize.Y)
            let shadowStep    = uniform.BlurDirection * (max 0.0f uniform.BlurShadowRadius / 4.0f) / size
            let highlightStep = uniform.BlurDirection * (max 0.0f uniform.BlurHighlightRadius / 4.0f) / size

            let mutable shadow = 0.0f
            let mutable highlight = 0.0f
            for i in -4 .. 4 do
                let o = float32 i
                shadow    <- shadow    + shadowsHighlightsMaskSampler.Sample(v.tc + o * shadowStep).X
                highlight <- highlight + shadowsHighlightsMaskSampler.Sample(v.tc + o * highlightStep).Y

            return V4f(shadow / 9.0f, highlight / 9.0f, 0.0f, 1.0f)
        }
            
    [<ReflectedDefinition>]
    let applyShadowsHighlights
        (c : float32)
        (shadowMask : float32)
        (highlightMask : float32)
        (highlightAmount : float32)
        (shadowAmount : float32) =
        let exponent = 2.8f   // Gamma.init.exponent
        let hStrength = min 1.0f (max 0.0f (highlightAmount * highlightMask))
        let sStrength = min 1.0f (max 0.0f (shadowAmount * shadowMask))
        let hDelta = hStrength * (pow c exponent - c)
        let sDelta = sStrength * ((1.0f - pow (1.0f - c) exponent) - c)
        min 1.0f (max 0.0f (c + hDelta + sDelta))

    [<ReflectedDefinition>]
    let clamp01 (x : float32) = min 1.0f (max 0.0f x)

    [<ReflectedDefinition>]
    let luma (c : V3f) = 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z

    [<ReflectedDefinition>]
    let levels (blackPoint : float32) (whitePoint : float32) (c : float32) =
        clamp01 ((c - blackPoint) / max 1e-5f (whitePoint - blackPoint))

    [<ReflectedDefinition>]
    let midtoneContrast (gain : float32) (offset : float32) (mask : float32) (c : float32) =
        clamp01 (c + mask * (clamp01 (gain * c + offset) - c))

    [<ReflectedDefinition>]
    let applySaturation (lum : float32) (gain : float32) (c : float32) =
        clamp01 (lum + gain * (c - lum))

    /// Nonlinear: moves toward sqrt(c) when brightening, toward c*c when darkening.
    [<ReflectedDefinition>]
    let applyBrightness (brightness : float32) (c : float32) =
        if brightness > 0.0f then c + brightness * (sqrt c - c)
        else c - brightness * (c * c - c)

    let hshColorsAdjustment (v : Vertex) =
        fragment {
            let raw = rgbCompositeSampler.Sample(v.tc)
            let bp, wp = uniform.BlackPoint, uniform.WhitePoint
            let src = V3f(levels bp wp raw.X, levels bp wp raw.Y, levels bp wp raw.Z)

            // shadows / highlights (mask: R = shadow, G = highlight)
            let mask = shadowsHighlightsMaskSampler.Sample(v.tc)
            let hAmt, sAmt = uniform.HighlightAmount, uniform.ShadowAmount
            let sh =
                V3f(applyShadowsHighlights src.X mask.X mask.Y hAmt sAmt,
                    applyShadowsHighlights src.Y mask.X mask.Y hAmt sAmt,
                    applyShadowsHighlights src.Z mask.X mask.Y hAmt sAmt)

            // midtone contrast, only where the levelled luminance is in the midtone band
            let lum = luma src
            let midtoneMask =
                if raw.W > 0.0f && lum >= uniform.MidtoneLow && lum <= uniform.MidtoneHigh then 1.0f else 0.0f
            let gain = 1.0f + min 1.0f (max -1.0f uniform.MidtoneContrastAdjustment)
            let offset = uniform.Midpoint * (1.0f - gain)
            let contrasted =
                V3f(midtoneContrast gain offset midtoneMask sh.X,
                    midtoneContrast gain offset midtoneMask sh.Y,
                    midtoneContrast gain offset midtoneMask sh.Z)

            // saturation
            let satGain = 1.0f + uniform.Saturation
            let l = luma contrasted
            let saturated =
                V3f(applySaturation l satGain contrasted.X,
                    applySaturation l satGain contrasted.Y,
                    applySaturation l satGain contrasted.Z)

            // brightness
            let brightness = min 1.0f (max -1.0f uniform.Brightness)
            return V4f(applyBrightness brightness saturated.X,
                       applyBrightness brightness saturated.Y,
                       applyBrightness brightness saturated.Z,
                       raw.W)
        }

    let hshShadowsHighlights (v : Vertex) =
        fragment {
            let rgb = rgbCompositeSampler.Sample(v.tc)
            let lum = luma rgb.XYZ
            let opaque = if rgb.W > 0.0f then 1.0f else 0.0f
            let shadowEnd = clamp01 uniform.ShadowTone
            let highlightStart = 1.0f - clamp01 uniform.HighlightTone

            // R = shadow, G = highlight
            return V4f(opaque * (1.0f - smoothstep 0.0f shadowEnd lum),
                       opaque * smoothstep highlightStart 1.0f lum,
                       0.0f, 1.0f)
        }

/// Testbed for the fullscreen shadow/highlight pass (PRo3D.Core.ShadowHighlight, see
/// docs/ShadowHighlight.md). The surfaces go through the same path as in PRo3D: rendered
/// offscreen (OffscreenSurfaces.render), optionally through the pass, copied into the window
/// (OffscreenSurfaces.blit).
///
///   OpcViewer <opc-dir> [<opc-dir> ...] [--shadow-highlight] [--samples <n>]
///
/// Keys: H toggles the pass, C recomputes black/white points, Up/Down midtone contrast
/// (Shift: white clip), Left/Right highlight amount (Shift: black clip),
/// PageUp/PageDown change the speed, WASD + mouse fly.
module ShadowHighlightViewer =

    type Options =
        {
            opcs            : list<string>
            shadowHighlight : bool
            samples         : int
        }

    let usage =
        String.concat Environment.NewLine [
            "usage: OpcViewer <opc-dir> [<opc-dir> ...] [--shadow-highlight] [--samples <n>]"
            "  <opc-dir>             an OPC, or a folder of OPCs (searched two levels deep)"
            "  --shadow-highlight    start with the shadow/highlight pass on (H toggles it)"
            "  --no-shadow-highlight start with it off (default)"
            "  --samples <n>         multisampling of window and surfaces (default 4)"
        ]

    let private isOpc (dir : string) =
        Directory.Exists(Path.Combine(dir, "patches")) || Directory.Exists(Path.Combine(dir, "Patches"))

    /// `dir` itself if it is an OPC, else the OPCs at most `depth` folders below it.
    let rec private findOpcs (depth : int) (dir : string) : list<string> =
        if isOpc dir then [ dir ]
        elif depth <= 0 || not (Directory.Exists dir) then []
        else Directory.GetDirectories dir |> Array.toList |> List.collect (findOpcs (depth - 1))

    let parseArgs (argv : array<string>) : Result<Options, string> =
        let rec go (o : Options) (args : list<string>) =
            match args with
            | [] ->
                match o.opcs with
                | [] -> Result.Error "no OPC found in the given folder(s)"
                | opcs -> Result.Ok { o with opcs = List.rev opcs }
            | "--shadow-highlight" :: rest    -> go { o with shadowHighlight = true } rest
            | "--no-shadow-highlight" :: rest -> go { o with shadowHighlight = false } rest
            | "--samples" :: n :: rest ->
                match Int32.TryParse n with
                | true, s when s >= 1 -> go { o with samples = s } rest
                | _ -> Result.Error (sprintf "--samples expects a positive number, got '%s'" n)
            | a :: _ when a.StartsWith "-" -> Result.Error (sprintf "unknown option '%s'" a)
            | dir :: rest ->
                match findOpcs 2 dir with
                | [] -> Result.Error (sprintf "no OPC in '%s'" dir)
                | found -> go { o with opcs = List.rev found @ o.opcs } rest
        go { opcs = []; shadowHighlight = false; samples = 4 } (Array.toList argv)

    let run (o : Options) =
    
        Aardvark.Init()

        use app = new OpenGlApplication()
        let win = app.CreateGameWindow(samples = o.samples)
        let runtime = win.Runtime
        // the OPC patches are prepared for the window's signature, so the offscreen
        // surfaces must use its sample count (OffscreenSurfaces.render)
        let samples = win.FramebufferSignature.Samples
        let signature =
            runtime.CreateFramebufferSignature [
                DefaultSemantic.Colors, TextureFormat.Rgba8
            ]

        let runner = runtime.CreateLoadRunner 1
        let serializer = FsPickler.CreateBinarySerializer()

        let loaded =
            o.opcs |> List.map (fun basePath ->
                Log.line "[ShadowHighlight] loading %s" basePath
                let h = PatchHierarchy.load serializer.Pickle serializer.UnPickle (OpcPaths.OpcPaths basePath)
                let bb =
                    match h.tree with
                    | QTree.Node (p, _) | QTree.Leaf p -> p.info.GlobalBoundingBox
                let sg =
                    Sg.patchLod win.FramebufferSignature runner basePath DefaultMetrics.mars2
                        false false ViewerModality.XYZ PatchLod.CoordinatesMapping.Local true
                        (PatchLod.toRoseTree h.tree)
                bb, sg
            )

        let bb = loaded |> List.fold (fun (acc : Box3d) (b, _) -> acc.Union b) Box3d.Invalid
        let diagonal = bb.Size.Length

        // planetary data: up is away from the body centre; small bodies around the origin: +Z
        let up = if bb.Center.Length > diagonal then bb.Center.Normalized else V3d.OOI
        let speed = AVal.init (diagonal / 20.0)
        let initialView = CameraView.lookAt bb.Max bb.Center up
        let view = initialView |> DefaultCameraController.controlWithSpeed speed win.Mouse win.Keyboard win.Time
        let near, far = diagonal / 10000.0, diagonal * 10.0
        let frustum = win.Sizes |> AVal.map (fun s -> Frustum.perspective 60.0 near far (float s.X / float (max 1 s.Y)))

        let enabled = cval o.shadowHighlight
        let report () = Log.line "[ShadowHighlight] pass %s" (if enabled.Value then "on" else "off")
        report ()

        let onKey key (f : unit -> unit) = win.Keyboard.KeyDown(key).Values.Add(fun _ -> f ())

        onKey Keys.H        (fun () -> transact (fun () -> enabled.Value <- not enabled.Value); report ())
        onKey Keys.PageUp   (fun () -> transact (fun () -> speed.Value <- speed.Value * 1.5))
        onKey Keys.PageDown (fun () -> transact (fun () -> speed.Value <- speed.Value / 1.5))

        let viewTrafo = view |> AVal.map CameraView.viewTrafo 
        let projTrafo = frustum |> AVal.map Frustum.projTrafo

        let fullscreenQuadGeometry =
            IndexedGeometry(
                Mode = IndexedGeometryMode.TriangleList,
                IndexArray =
                    ([| 0; 1; 2; 0; 2; 3 |] :> Array),
                IndexedAttributes =
                    SymDict.ofList [
                        DefaultSemantic.Positions,
                        ([|
                            V3f(-1.0f, -1.0f, 0.0f)
                            V3f( 1.0f, -1.0f, 0.0f)
                            V3f( 1.0f,  1.0f, 0.0f)
                            V3f(-1.0f,  1.0f, 0.0f)
                        |] :> Array)

                        DefaultSemantic.DiffuseColorCoordinates,
                        ([|
                            V2f(0.0f, 0.0f)
                            V2f(1.0f, 0.0f)
                            V2f(1.0f, 1.0f)
                            V2f(0.0f, 1.0f)
                        |] :> Array)
                    ]
            )

        let renderToTexture (size : aval<V2i>) (sg : ISg) =
            RenderTask.renderToColor size (runtime.CompileRender(signature, sg))

        let passSize = win.Sizes |> AVal.map (fun s -> V2i(max 1 s.X, max 1 s.Y))

        let initialSettings =
            {
                highlightAdjustments = ToneAdjustment.init
                shadowAdjustments    = ToneAdjustment.init
                blackWhiteClip       = { blackClipPercentile = 1.0f; whiteClipPercentile = 1.0f }
            }
        let settings = cval initialSettings

        let maskPass (scene : aval<IBackendTexture>) =
            Sg.ofIndexedGeometry fullscreenQuadGeometry
            |> Sg.texture "RgbCompositeTexture" scene
            |> Sg.uniform "HighlightTone" (settings |> AVal.map (fun s -> s.highlightAdjustments.tone))
            |> Sg.uniform "ShadowTone"    (settings |> AVal.map (fun s -> s.shadowAdjustments.tone))
            |> Sg.shader { do! hshShadowsHighlights }
            |> renderToTexture passSize

        let blurPass (direction : V2f) (input : aval<IBackendTexture>) =
            Sg.ofIndexedGeometry fullscreenQuadGeometry
            |> Sg.texture "ShadowsHighlightsMaskTexture" input
            |> Sg.uniform "BlurTextureSize"     (passSize |> AVal.map (fun s -> V2f s))
            |> Sg.uniform "BlurShadowRadius"    (settings |> AVal.map (fun s -> s.shadowAdjustments.radius))
            |> Sg.uniform "BlurHighlightRadius" (settings |> AVal.map (fun s -> s.highlightAdjustments.radius))
            |> Sg.uniform "BlurDirection"       (AVal.constant direction)
            |> Sg.shader { do! boxBlur }
            |> renderToTexture passSize
            
        let surfaces =
            loaded
            |> List.map snd
            |> Sg.ofList
            |> Sg.effect [
                Aardvark.Opc.Shader.stableTrafo |> toEffect
                DefaultSurfaces.constantColor C4f.White |> toEffect
                DefaultSurfaces.diffuseTexture |> toEffect
            ]
        
        let offscreen = OffscreenSurfaces.inPriorityGroups viewTrafo projTrafo (AList.single surfaces)
        let color, depth = OffscreenSurfaces.render runtime samples win.Sizes offscreen
        let rawScene = ShadowHighlight.blit enabled runtime samples samples win.Sizes color depth

        let resolvedColor =
            Sg.ofIndexedGeometry fullscreenQuadGeometry
            |> Sg.texture "SceneColor" color
            |> Sg.uniform "SceneSize" win.Sizes
            |> Sg.uniform "SceneSamples" (AVal.constant samples)
            |> Sg.shader { do! resolveScene }
            |> renderToTexture passSize

        let blurredMask = resolvedColor |> maskPass |> blurPass V2f.IO |> blurPass V2f.OI

        // ---- CPU pass: runs only when C is pressed ----------------------------------

        let cpuResults = cval CpuResults.init

        let recomputeCpu () =
            let sw = Diagnostics.Stopwatch.StartNew()
            // force outside of transact: brings the offscreen scene up to date and returns it
            let tex = AVal.force resolvedColor
            let img = tex.Download().ToPixImage<byte>(Col.Format.RGBA)
            let clip = settings.Value.blackWhiteClip
            let res = CpuResults.computeClipPoints img clip.blackClipPercentile clip.whiteClipPercentile
            transact (fun () -> cpuResults.Value <- res)
            Log.line "[CPU] black %.3f  white %.3f  (%dms)" res.blackPoint res.whitePoint sw.ElapsedMilliseconds

        win.Keyboard.KeyDown(Keys.C).Values.Add(fun _ -> recomputeCpu ())

        let brightness = cval 0.0f
        let saturation = cval 0.0f
        let midtoneContrastAdjustment = cval 0.0f

        let adjustPass =
            Sg.fullScreenQuad
            |> Sg.texture "RgbCompositeTexture" resolvedColor
            |> Sg.texture "ShadowsHighlightsMaskTexture" blurredMask
            |> Sg.uniform "Brightness" brightness
            |> Sg.uniform "Saturation" saturation
            |> Sg.uniform "MidtoneContrastAdjustment" midtoneContrastAdjustment
            |> Sg.uniform "Midpoint"    (AVal.constant Midtone.init.mid)
            |> Sg.uniform "MidtoneLow"  (AVal.constant Midtone.init.low)
            |> Sg.uniform "MidtoneHigh" (AVal.constant Midtone.init.high)
            |> Sg.uniform "HighlightAmount" (settings |> AVal.map (fun s -> s.highlightAdjustments.amount))
            |> Sg.uniform "ShadowAmount"    (settings |> AVal.map (fun s -> s.shadowAdjustments.amount))
            |> Sg.uniform "BlackPoint" (cpuResults |> AVal.map (fun r -> r.blackPoint))
            |> Sg.uniform "WhitePoint" (cpuResults |> AVal.map (fun r -> r.whitePoint))
            |> Sg.shader {
                do! DefaultSurfaces.trafo
                do! hshColorsAdjustment
            }

        let clampTo lo hi (v : float32) = v |> max lo |> min hi

        let updateSettings f = transact (fun () -> settings.Value <- f settings.Value)

        let changeMidtoneContrast d =
            transact (fun () ->
                midtoneContrastAdjustment.Value <- clampTo (-1.0f) 1.0f (midtoneContrastAdjustment.Value + d))
            Log.line "[Midtone] contrast %.1f" midtoneContrastAdjustment.Value

        let changeHighlightAmount d =
            updateSettings (fun s ->
                let h = s.highlightAdjustments
                { s with highlightAdjustments = { h with amount = clampTo 0.0f 1.0f (h.amount + d) } })
            Log.line "[ShadowHighlight] highlight amount %.1f" settings.Value.highlightAdjustments.amount

        let changeShadowAmount d =
            updateSettings (fun s ->
                let sh = s.shadowAdjustments
                { s with shadowAdjustments = { sh with amount = clampTo 0.0f 1.0f (sh.amount + d) } })
            Log.line "[ShadowHighlight] shadow amount %.1f" settings.Value.shadowAdjustments.amount

        // clip values are in percent; each end limited to 0..49.9 %
        // (change value if needed)
        let clipStep = 5.0f

        let changeClip (dBlack : float32) (dWhite : float32) =
            updateSettings (fun s ->
                let c = s.blackWhiteClip
                { s with
                    blackWhiteClip =
                        { blackClipPercentile = clampTo 0.0f 49.9f (c.blackClipPercentile + dBlack)
                          whiteClipPercentile = clampTo 0.0f 49.9f (c.whiteClipPercentile + dWhite) } })
            let c = settings.Value.blackWhiteClip
            Log.line "[Clip] black %.1f %%  white %.1f %%" c.blackClipPercentile c.whiteClipPercentile

        let shiftDown () =
            AVal.force (win.Keyboard.IsDown Keys.LeftShift) || AVal.force (win.Keyboard.IsDown Keys.RightShift)

        // Up/Down: midtone contrast, Shift+Up/Down: white clip
        onKey Keys.Up    (fun () -> if shiftDown () then changeClip 0.0f clipStep      else changeShadowAmount 0.1f)
        onKey Keys.Down  (fun () -> if shiftDown () then changeClip 0.0f (-clipStep)   else changeShadowAmount (-0.1f))
        // Left/Right: highlight amount, Shift+Left/Right: black clip
        onKey Keys.Right (fun () -> if shiftDown () then changeClip clipStep 0.0f      else changeHighlightAmount 0.1f)
        onKey Keys.Left  (fun () -> if shiftDown () then changeClip (-clipStep) 0.0f   else changeHighlightAmount (-0.1f))
        let final =
            Sg.ofList [
                adjustPass |> Sg.onOff enabled
                rawScene |> Sg.onOff (enabled |> AVal.map not)
            ]

        win.RenderTask <- runtime.CompileRender(win.FramebufferSignature, final)
        win.Run()
        0
