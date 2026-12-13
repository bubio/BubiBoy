namespace BubiBoy.App

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Media
open Avalonia.Media.Imaging
open Avalonia.Platform
open BubiBoy.Core
open BubiBoy.IO

type internal VideoDisplay(initialFilter: AppSettings.VideoFilter) as this =
    inherit Control()

    [<Literal>]
    let LcdGridScale = 2

    [<Literal>]
    let LcdSubpixelScale = 3

    let displayBitmap = FramebufferBitmap.createBitmap ()

    let displayBytes =
        Array.zeroCreate<byte> (Hardware.ScreenWidth * Hardware.ScreenHeight * 4)

    let lcdGridWidth = Hardware.ScreenWidth * LcdGridScale
    let lcdGridHeight = Hardware.ScreenHeight * LcdGridScale

    let lcdGridBitmap =
        new WriteableBitmap(
            PixelSize(lcdGridWidth, lcdGridHeight),
            Vector(96.0, 96.0),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul
        )

    let lcdGridBytes = Array.zeroCreate<byte> (lcdGridWidth * lcdGridHeight * 4)
    let lcdSubpixelWidth = Hardware.ScreenWidth * LcdSubpixelScale
    let lcdSubpixelHeight = Hardware.ScreenHeight * LcdSubpixelScale

    let lcdSubpixelBitmap =
        new WriteableBitmap(
            PixelSize(lcdSubpixelWidth, lcdSubpixelHeight),
            Vector(96.0, 96.0),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul
        )

    let lcdSubpixelBytes =
        Array.zeroCreate<byte> (lcdSubpixelWidth * lcdSubpixelHeight * 4)

    let mutable selectedFilter = initialFilter
    let mutable disposed = false
    // 0 = plain bitmap, 1 = LCD grid, 2 = LCD subpixel. Updated by Render
    // from the actual display scale so PresentFrame only builds the variant
    // that will be drawn instead of both every frame.
    let mutable lcdVariant = 0
    let mutable generatedVariant = -1

    // Channel adjustment is a pure byte -> byte function; precompute it once
    // instead of calling Math.Pow per pixel per frame.
    let adjustLut =
        Array.init 256 (fun value ->
            let normalized = float value / 255.0
            let gammaAdjusted = Math.Pow(normalized, 0.94)
            let contrasted = Math.Clamp((gammaAdjusted - 0.5) * 1.04 + 0.5, 0.0, 1.0)
            byte (Math.Round(contrasted * 255.0)))

    let makeScaleLut factor =
        Array.init 256 (fun value -> byte (Math.Clamp(Math.Round(float value * factor), 0.0, 255.0)))

    // The only scale factors the LCD variants use, as LUTs hoisted out of
    // the pixel loops.
    let lutFull = makeScaleLut 1.0
    let lutDim = makeScaleLut 0.94
    let lutBright = makeScaleLut 1.04
    let lutSoft = makeScaleLut 0.96
    let lutDimBright = makeScaleLut (0.94 * 1.04)
    let lutDimSoft = makeScaleLut (0.94 * 0.96)

    let adjustChannel value = adjustLut[int value]

    let writeLcdGridBytes () =
        for sourceY in 0 .. Hardware.ScreenHeight - 1 do
            for sourceX in 0 .. Hardware.ScreenWidth - 1 do
                let sourceOffset = (sourceY * Hardware.ScreenWidth + sourceX) * 4
                let blue = int (adjustChannel displayBytes[sourceOffset])
                let green = int (adjustChannel displayBytes[sourceOffset + 1])
                let red = int (adjustChannel displayBytes[sourceOffset + 2])
                let alpha = displayBytes[sourceOffset + 3]

                for pixelY in 0 .. LcdGridScale - 1 do
                    for pixelX in 0 .. LcdGridScale - 1 do
                        let lut =
                            if pixelX = LcdGridScale - 1 || pixelY = LcdGridScale - 1 then
                                lutDim
                            else
                                lutFull

                        let outputX = sourceX * LcdGridScale + pixelX
                        let outputY = sourceY * LcdGridScale + pixelY
                        let outputOffset = (outputY * lcdGridWidth + outputX) * 4
                        lcdGridBytes[outputOffset] <- lut[blue]
                        lcdGridBytes[outputOffset + 1] <- lut[green]
                        lcdGridBytes[outputOffset + 2] <- lut[red]
                        lcdGridBytes[outputOffset + 3] <- alpha

        FramebufferBitmap.writeBytesInto lcdGridBytes lcdGridBitmap

    let writeLcdSubpixelBytes () =
        for sourceY in 0 .. Hardware.ScreenHeight - 1 do
            for sourceX in 0 .. Hardware.ScreenWidth - 1 do
                let sourceOffset = (sourceY * Hardware.ScreenWidth + sourceX) * 4
                let blue = int (adjustChannel displayBytes[sourceOffset])
                let green = int (adjustChannel displayBytes[sourceOffset + 1])
                let red = int (adjustChannel displayBytes[sourceOffset + 2])
                let alpha = displayBytes[sourceOffset + 3]

                for pixelY in 0 .. LcdSubpixelScale - 1 do
                    let dimRow = pixelY = LcdSubpixelScale - 1

                    for pixelX in 0 .. LcdSubpixelScale - 1 do
                        let redLut =
                            if dimRow then
                                if pixelX = 0 then lutDimBright else lutDimSoft
                            elif pixelX = 0 then
                                lutBright
                            else
                                lutSoft

                        let greenLut =
                            if dimRow then
                                if pixelX = 1 then lutDimBright else lutDimSoft
                            elif pixelX = 1 then
                                lutBright
                            else
                                lutSoft

                        let blueLut =
                            if dimRow then
                                if pixelX = 2 then lutDimBright else lutDimSoft
                            elif pixelX = 2 then
                                lutBright
                            else
                                lutSoft

                        let outputX = sourceX * LcdSubpixelScale + pixelX
                        let outputY = sourceY * LcdSubpixelScale + pixelY
                        let outputOffset = (outputY * lcdSubpixelWidth + outputX) * 4
                        lcdSubpixelBytes[outputOffset] <- blueLut[blue]
                        lcdSubpixelBytes[outputOffset + 1] <- greenLut[green]
                        lcdSubpixelBytes[outputOffset + 2] <- redLut[red]
                        lcdSubpixelBytes[outputOffset + 3] <- alpha

        FramebufferBitmap.writeBytesInto lcdSubpixelBytes lcdSubpixelBitmap

    let writeLcdBytes () =
        match lcdVariant with
        | 1 -> writeLcdGridBytes ()
        | 2 -> writeLcdSubpixelBytes ()
        | _ -> ()

        generatedVariant <- lcdVariant

    let destinationRect () =
        let width = this.Bounds.Width
        let height = this.Bounds.Height

        if width <= 0.0 || height <= 0.0 then
            Rect()
        else
            let scale =
                Math.Min(width / float Hardware.ScreenWidth, height / float Hardware.ScreenHeight)

            let displayWidth = float Hardware.ScreenWidth * scale
            let displayHeight = float Hardware.ScreenHeight * scale
            Rect((width - displayWidth) / 2.0, (height - displayHeight) / 2.0, displayWidth, displayHeight)

    let drawBitmap (context: DrawingContext) bitmap sourceWidth sourceHeight destination =
        context.DrawImage(bitmap, Rect(0.0, 0.0, sourceWidth, sourceHeight), destination)

    do
        this.ClipToBounds <- true
        this.Focusable <- false
        this.IsHitTestVisible <- false
        FramebufferBitmap.writeBytesInto displayBytes displayBitmap
        writeLcdBytes ()

    member _.SetVideoFilter(filter: AppSettings.VideoFilter) =
        selectedFilter <- filter

        match filter with
        | AppSettings.Off -> RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None)
        | AppSettings.Smooth
        | AppSettings.Lcd -> RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality)

        this.InvalidateVisual()

    member _.PresentFrame(pixels: uint32[]) =
        FramebufferBitmap.copyToBgraBytes pixels displayBytes
        FramebufferBitmap.writeBytesInto displayBytes displayBitmap

        if selectedFilter = AppSettings.Lcd then
            writeLcdBytes ()

        this.InvalidateVisual()

    member _.Dispose() =
        if not disposed then
            disposed <- true
            lcdGridBitmap.Dispose()
            lcdSubpixelBitmap.Dispose()
            displayBitmap.Dispose()

    override _.Render(context: DrawingContext) =
        let destination = destinationRect ()

        if destination.Width > 0.0 && destination.Height > 0.0 then
            match selectedFilter with
            | AppSettings.Lcd ->
                let displayScale = destination.Width / float Hardware.ScreenWidth

                lcdVariant <-
                    if displayScale <= 1.0 then 0
                    elif displayScale < float LcdSubpixelScale then 1
                    else 2

                if generatedVariant <> lcdVariant then
                    writeLcdBytes ()

                if displayScale <= 1.0 then
                    drawBitmap
                        context
                        displayBitmap
                        (float Hardware.ScreenWidth)
                        (float Hardware.ScreenHeight)
                        destination
                elif displayScale < float LcdSubpixelScale then
                    drawBitmap context lcdGridBitmap (float lcdGridWidth) (float lcdGridHeight) destination
                else
                    drawBitmap context lcdSubpixelBitmap (float lcdSubpixelWidth) (float lcdSubpixelHeight) destination
            | _ ->
                drawBitmap context displayBitmap (float Hardware.ScreenWidth) (float Hardware.ScreenHeight) destination

    override _.MeasureOverride(availableSize: Size) =
        let desiredWidth =
            if Double.IsInfinity availableSize.Width then
                float Hardware.ScreenWidth
            else
                availableSize.Width

        let desiredHeight =
            if Double.IsInfinity availableSize.Height then
                float Hardware.ScreenHeight
            else
                availableSize.Height

        Size(desiredWidth, desiredHeight)
