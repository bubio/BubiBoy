namespace BubiBoy.Core

open System

/// Renders DMG and CGB scanlines from bus-visible video state.
module Video =
    /// The number of pixels in a complete framebuffer.
    [<Literal>]
    let FramebufferPixels = Hardware.ScreenWidth * Hardware.ScreenHeight

    /// The default DMG palette as opaque BGRA colors.
    let DmgColors: uint32[] = [| 0xFFE0F8D0u; 0xFF88C070u; 0xFF346856u; 0xFF081820u |]

    /// Creates a framebuffer filled with the lightest DMG color.
    let blankFrame () =
        Array.create FramebufferPixels DmgColors[0]

    let private bitSet bit value = value &&& (1uy <<< bit) <> 0uy

    let private io index (memory: Bus.Memory) = Bus.rawIoByte index memory

    let private paletteShade palette colorNumber =
        int ((palette >>> (colorNumber * 2)) &&& 0x03uy)

    let private pixelColor palette colorNumber =
        DmgColors[paletteShade palette colorNumber]

    let private compatibilityColorNumber palette colorNumber = paletteShade palette colorNumber

    module private CgbColor =
        [<Literal>]
        let private DisplayGamma = 2.2

        let private decode channel =
            Math.Pow(float channel / 31.0, DisplayGamma)

        let private encode channel =
            let linear = Math.Clamp(channel, 0.0, 1.0)

            let srgb =
                if linear <= 0.0031308 then
                    linear * 12.92
                else
                    1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055

            uint32 (Math.Round(srgb * 255.0))

        let private convert raw =
            let red = decode (raw &&& 0x1F)
            let green = decode ((raw >>> 5) &&& 0x1F)
            let blue = decode ((raw >>> 10) &&& 0x1F)

            // Approximate the reflective CGB LCD's pigment cross-talk in linear light.
            let correctedRed = red * 0.86 + green * 0.08 + blue * 0.06
            let correctedGreen = red * 0.12 + green * 0.78 + blue * 0.10
            let correctedBlue = red * 0.05 + green * 0.12 + blue * 0.83

            let outputRed = encode correctedRed
            let outputGreen = encode correctedGreen
            let outputBlue = encode correctedBlue
            0xFF000000u ||| (outputRed <<< 16) ||| (outputGreen <<< 8) ||| outputBlue

        let table = Array.init 0x8000 convert

    /// Converts one RGB555 CGB palette color to display-ready sRGB with LCD color correction.
    let cgbColorFromRgb555 color =
        CgbColor.table[int (color &&& 0x7FFFus)]

    let private cgbColor (paletteRamByte: int -> Bus.Memory -> byte) palette colorNumber memory =
        let index = palette * 8 + colorNumber * 2
        let low = uint16 (paletteRamByte index memory)
        let high = uint16 (paletteRamByte (index + 1) memory)
        let raw = low ||| (high <<< 8)
        cgbColorFromRgb555 raw

    let private unsignedTileAddress tileIndex row = 0x8000 + int tileIndex * 16 + row * 2

    let private signedTileAddress tileIndex row =
        let signedIndex =
            if tileIndex < 128uy then
                int tileIndex
            else
                int tileIndex - 256

        0x9000 + signedIndex * 16 + row * 2

    let private tileAddress lcdc tileIndex row =
        if bitSet 4 lcdc then
            unsignedTileAddress tileIndex row
        else
            signedTileAddress tileIndex row

    let private backgroundTileMapBase lcdc =
        if bitSet 3 lcdc then 0x9C00 else 0x9800

    let private windowTileMapBase lcdc =
        if bitSet 6 lcdc then 0x9C00 else 0x9800

    [<Struct>]
    type private Sprite =
        { Index: int
          X: int
          Y: int
          TileIndex: byte
          Attributes: byte }

    type private RenderScratch =
        private
            { Sprites: Sprite[]
              BackgroundShades: byte[]
              BackgroundPriority: bool[]
              BgColors: uint32[]
              ObjColors: uint32[] }

    let private createScratch () =
        { Sprites = Array.zeroCreate<Sprite> 10
          BackgroundShades = Array.zeroCreate<byte> Hardware.ScreenWidth
          BackgroundPriority = Array.zeroCreate<bool> Hardware.ScreenWidth
          BgColors = Array.zeroCreate<uint32> 32
          ObjColors = Array.zeroCreate<uint32> 32 }

    let private threadScratch =
        new System.Threading.ThreadLocal<RenderScratch>(fun () -> createScratch ())

    let private coordinateSpritePriority memory =
        Bus.mode memory <> Hardware.Cgb || io 0x6C memory &&& 0x01uy <> 0uy

    // Ordering that reproduces the previous Seq.sortWith / Seq.sortByDescending: returns
    // a positive value when `a` should be drawn before `b` (later draws win on screen).
    let private compareSprites coordinatePriority (a: Sprite) (b: Sprite) =
        if coordinatePriority then
            match compare b.X a.X with
            | 0 -> compare b.Index a.Index
            | result -> result
        else
            compare b.Index a.Index

    // Fills `sprites` with up to 10 on-line sprites (first 10 by OAM index, matching the
    // hardware limit), ordered for drawing, and returns how many were written. No seq,
    // enumerator, or intermediate sort allocations.
    let private collectLineSprites (memory: Bus.Memory) spriteHeight y (sprites: Sprite[]) =
        let mutable count = 0
        let mutable spriteIndex = 0

        while spriteIndex <= 39 && count < 10 do
            let baseIndex = spriteIndex * 4
            let spriteY = int (Bus.rawOamByte baseIndex memory) - 16
            let yInSprite = y - spriteY

            if yInSprite >= 0 && yInSprite < spriteHeight then
                sprites[count] <-
                    { Index = spriteIndex
                      Y = spriteY
                      X = int (Bus.rawOamByte (baseIndex + 1) memory) - 8
                      TileIndex = Bus.rawOamByte (baseIndex + 2) memory
                      Attributes = Bus.rawOamByte (baseIndex + 3) memory }

                count <- count + 1

            spriteIndex <- spriteIndex + 1

        let coordinatePriority = coordinateSpritePriority memory

        for i in 1 .. count - 1 do
            let current = sprites[i]
            let mutable j = i - 1

            while j >= 0 && compareSprites coordinatePriority sprites[j] current > 0 do
                sprites[j + 1] <- sprites[j]
                j <- j - 1

            sprites[j + 1] <- current

        count

    // Resolves all BG/OBJ palette colors for the line up front (8 palettes x
    // 4 color numbers) so the pixel loops are plain table lookups. For DMG
    // and compatibility modes only palette slots 0/1 are reachable, matching
    // the previous per-pixel resolution exactly.
    let private resolveLineColors memory (scratch: RenderScratch) =
        let bgp = io 0x47 memory
        let obp0 = io 0x48 memory
        let obp1 = io 0x49 memory

        match Bus.mode memory with
        | Hardware.Dmg ->
            for palette in 0..7 do
                for colorNumber in 0..3 do
                    scratch.BgColors[palette * 4 + colorNumber] <- pixelColor bgp colorNumber

                    scratch.ObjColors[palette * 4 + colorNumber] <-
                        pixelColor (if palette = 1 then obp1 else obp0) colorNumber
        | Hardware.CgbCompatibility ->
            for palette in 0..7 do
                for colorNumber in 0..3 do
                    scratch.BgColors[palette * 4 + colorNumber] <-
                        cgbColor Bus.rawBgPaletteByte 0 (compatibilityColorNumber bgp colorNumber) memory

                    scratch.ObjColors[palette * 4 + colorNumber] <-
                        cgbColor
                            Bus.rawObjPaletteByte
                            palette
                            (compatibilityColorNumber (if palette = 1 then obp1 else obp0) colorNumber)
                            memory
        | Hardware.Cgb ->
            for palette in 0..7 do
                for colorNumber in 0..3 do
                    scratch.BgColors[palette * 4 + colorNumber] <-
                        cgbColor Bus.rawBgPaletteByte palette colorNumber memory

                    scratch.ObjColors[palette * 4 + colorNumber] <-
                        cgbColor Bus.rawObjPaletteByte palette colorNumber memory

    // Renders the background/window layer one tile row segment at a time:
    // tile index, attributes, and the two bitplane bytes are fetched once
    // per tile instead of once per pixel.
    let private renderBackgroundLine memory lcdc y (scratch: RenderScratch) (framebuffer: uint32[]) =
        let lineStart = y * Hardware.ScreenWidth
        let isCgb = Bus.mode memory = Hardware.Cgb
        let bgEnabled = bitSet 0 lcdc
        let scx = int (io 0x43 memory)
        let scy = int (io 0x42 memory)
        let wx = int (io 0x4B memory) - 7
        let wy = int (io 0x4A memory)
        let windowLine = bitSet 5 lcdc && y >= wy && y - wy < 256

        let windowStartX =
            if windowLine && wx < Hardware.ScreenWidth then
                max wx 0
            else
                Hardware.ScreenWidth

        let mutable x = 0

        while x < Hardware.ScreenWidth do
            let inWindow = x >= windowStartX
            let regionEnd = if inWindow then Hardware.ScreenWidth else windowStartX

            if not inWindow && not bgEnabled then
                // Background disabled: color 0, palette 0, no priority.
                while x < regionEnd do
                    scratch.BackgroundShades[x] <- 0uy
                    scratch.BackgroundPriority[x] <- false
                    framebuffer[lineStart + x] <- scratch.BgColors[0]
                    x <- x + 1
            else
                let sourceX = if inWindow then x - wx else (x + scx) &&& 0xFF

                let sourceY = if inWindow then y - wy else (y + scy) &&& 0xFF

                let tileMapBase =
                    if inWindow then
                        windowTileMapBase lcdc
                    else
                        backgroundTileMapBase lcdc

                let tileMapAddress = tileMapBase + (sourceY / 8) * 32 + sourceX / 8
                let tileIndex = Bus.rawVramBankByte 0 tileMapAddress memory

                let attributes =
                    if isCgb then
                        Bus.rawVramBankByte 1 tileMapAddress memory
                    else
                        0uy

                let row =
                    if bitSet 6 attributes then
                        7 - (sourceY % 8)
                    else
                        sourceY % 8

                let address = tileAddress lcdc tileIndex row
                let bank = int ((attributes >>> 3) &&& 0x01uy)
                let low = Bus.rawVramBankByte bank address memory
                let high = Bus.rawVramBankByte bank (address + 1) memory
                let palette = int (attributes &&& 0x07uy)
                let priority = bitSet 7 attributes
                let xFlip = bitSet 5 attributes
                let segmentLength = min (8 - (sourceX % 8)) (regionEnd - x)

                for i in 0 .. segmentLength - 1 do
                    let columnInTile = (sourceX + i) % 8
                    let column = if xFlip then 7 - columnInTile else columnInTile
                    let shift = 7 - column

                    let colorNumber =
                        int (((low >>> shift) &&& 0x01uy) ||| (((high >>> shift) &&& 0x01uy) <<< 1))

                    scratch.BackgroundShades[x] <- byte colorNumber
                    scratch.BackgroundPriority[x] <- priority
                    framebuffer[lineStart + x] <- scratch.BgColors[palette * 4 + colorNumber]
                    x <- x + 1

    let private renderSpriteLine (memory: Bus.Memory) lcdc y (scratch: RenderScratch) (framebuffer: uint32[]) =
        if bitSet 1 lcdc then
            let spriteHeight = if bitSet 2 lcdc then 16 else 8
            let sprites = scratch.Sprites
            let count = collectLineSprites memory spriteHeight y sprites
            let isCgb = Bus.mode memory = Hardware.Cgb

            for spriteSlot in 0 .. count - 1 do
                let sprite = sprites[spriteSlot]

                let tileIndex =
                    if spriteHeight = 16 then
                        sprite.TileIndex &&& 0xFEuy
                    else
                        sprite.TileIndex

                let attributes = sprite.Attributes

                let cgbPalette =
                    if isCgb then int (attributes &&& 0x07uy)
                    elif bitSet 4 attributes then 1
                    else 0

                let cgbTileBank = if isCgb then int ((attributes >>> 3) &&& 0x01uy) else 0

                let xFlip = bitSet 5 attributes
                let yFlip = bitSet 6 attributes
                let behindBackground = bitSet 7 attributes

                let yInSprite = y - sprite.Y

                if yInSprite >= 0 && yInSprite < spriteHeight then
                    let sourceY = if yFlip then spriteHeight - 1 - yInSprite else yInSprite

                    let tileOffset = if spriteHeight = 16 && sourceY >= 8 then 1 else 0
                    let row = sourceY % 8
                    let address = unsignedTileAddress (tileIndex + byte tileOffset) row
                    let low = Bus.rawVramBankByte cgbTileBank address memory
                    let high = Bus.rawVramBankByte cgbTileBank (address + 1) memory

                    for xInSprite in 0..7 do
                        let x = sprite.X + xInSprite

                        if x >= 0 && x < Hardware.ScreenWidth then
                            let sourceX = if xFlip then 7 - xInSprite else xInSprite
                            let shift = 7 - sourceX

                            let colorNumber =
                                int (((low >>> shift) &&& 0x01uy) ||| (((high >>> shift) &&& 0x01uy) <<< 1))

                            if colorNumber <> 0 then
                                let pixelIndex = y * Hardware.ScreenWidth + x
                                let backgroundIsOpaque = scratch.BackgroundShades[x] <> 0uy
                                let backgroundWins = scratch.BackgroundPriority[x] && backgroundIsOpaque

                                if not backgroundWins && (not behindBackground || not backgroundIsOpaque) then
                                    framebuffer[pixelIndex] <- scratch.ObjColors[cgbPalette * 4 + colorNumber]

    let private renderScanlineWithScratch y memory (framebuffer: uint32[]) scratch =
        let lcdc = io 0x40 memory

        if y >= 0 && y < Hardware.ScreenHeight then
            let lineStart = y * Hardware.ScreenWidth

            if bitSet 7 lcdc then
                resolveLineColors memory scratch
                renderBackgroundLine memory lcdc y scratch framebuffer
                renderSpriteLine memory lcdc y scratch framebuffer
            else
                for x in 0 .. Hardware.ScreenWidth - 1 do
                    framebuffer[lineStart + x] <- DmgColors[0]

    /// Renders one scanline using temporary scratch storage.
    let renderScanline y memory (framebuffer: uint32[]) =
        renderScanlineWithScratch y memory framebuffer (createScratch ())

    let internal renderScanlineReusable y memory (framebuffer: uint32[]) =
        renderScanlineWithScratch y memory framebuffer threadScratch.Value

    /// Renders a complete frame from the current bus state.
    let renderFrame memory =
        let lcdc = io 0x40 memory
        let framebuffer = blankFrame ()
        let scratch = createScratch ()

        if bitSet 7 lcdc then
            for y in 0 .. Hardware.ScreenHeight - 1 do
                renderScanlineWithScratch y memory framebuffer scratch

        framebuffer
