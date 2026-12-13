namespace BubiBoy.Core

open System
open System.Security.Cryptography

/// Maps CPU addresses to cartridge and hardware devices and advances shared hardware state.
module Bus =
    type private BootRomKind =
        | Dmg
        | Cgb

    type private BootRom =
        { Kind: BootRomKind
          Bytes: byte[]
          Sha256: string
          Enabled: bool }

    /// Fields of bus state that change rarely (cartridge/bank/mode switches,
    /// joypad input, snapshot restore). They live in a shared record so the
    /// per-instruction working copy of Memory stays small; replacing one of
    /// these fields copies this record instead, which is the rarer path.
    type private ColdState =
        { Cart: CartridgeMemory.CartridgeImage
          GameMode: Hardware.GameBoyMode
          Boot: BootRom option
          VramData: byte[]
          WramData: byte[]
          OamData: byte[]
          IoData: byte[]
          HramData: byte[]
          VramBankIndex: int
          WramBankIndex: int
          BgPaletteData: byte[]
          ObjPaletteData: byte[]
          IsDoubleSpeed: bool
          SpeedSwitchArmed: bool
          JoypadState: Joypad.State }

    /// Represents the complete mutable-memory and device state visible through the CPU bus.
    type Memory =
        private
            { Cold: ColdState
              mutable HdmaSource: uint16
              mutable HdmaDestination: uint16
              mutable HdmaRemaining: int
              mutable HdmaActive: bool
              mutable Timer: Timer.State
              mutable Lcd: Lcd.State
              mutable Apu: Apu.State
              mutable PendingApuCycles: int
              InterruptEnable: byte }


    /// Contains a serializable copy of bus-owned memory and device state.
    type Snapshot =
        { CartridgeSnapshot: CartridgeMemory.Snapshot
          ModeSnapshot: Hardware.GameBoyMode
          BootRomEnabledSnapshot: bool
          BootRomSha256Snapshot: string option
          VramSnapshot: byte[]
          WramSnapshot: byte[]
          OamSnapshot: byte[]
          IoSnapshot: byte[]
          HramSnapshot: byte[]
          VramBankSnapshot: int
          WramBankSnapshot: int
          BgPaletteRamSnapshot: byte[]
          ObjPaletteRamSnapshot: byte[]
          DoubleSpeedSnapshot: bool
          SpeedSwitchPreparedSnapshot: bool
          HdmaSourceSnapshot: uint16
          HdmaDestinationSnapshot: uint16
          HdmaRemainingSnapshot: int
          HdmaActiveSnapshot: bool
          TimerSnapshot: Timer.State
          LcdSnapshot: Lcd.State
          JoypadSnapshot: Joypad.State
          ApuSnapshot: Apu.StateSnapshot
          InterruptEnableSnapshot: byte }

    /// The size of one CGB video RAM bank in bytes.
    [<Literal>]
    let VramBankSize = 8 * 1024

    /// The total CGB video RAM size in bytes.
    [<Literal>]
    let VramSize = 2 * VramBankSize

    /// The size of one CGB work RAM bank in bytes.
    [<Literal>]
    let WramBankSize = 4 * 1024

    /// The total CGB work RAM size in bytes.
    [<Literal>]
    let WramSize = 8 * WramBankSize

    /// The object attribute memory size in bytes.
    [<Literal>]
    let OamSize = 160

    /// The memory-mapped I/O register area size in bytes.
    [<Literal>]
    let IoSize = 128

    /// The high RAM size in bytes.
    [<Literal>]
    let HramSize = 127

    [<Literal>]
    let private OamDmaProgressIndex = 0x7F

    [<Literal>]
    let private TimerReloadMarkerIndex = 0x7E

    [<Literal>]
    let private InternalStateSignatureIndex = 0x7D

    [<Literal>]
    let private InternalStateSignature = 0xB7uy

    let private postBootIo mode =
        let io = Array.zeroCreate<byte> IoSize
        io[0x00] <- 0xCFuy
        io[0x01] <- 0x00uy
        io[0x02] <- 0x7Euy
        io[0x04] <- 0x18uy
        io[0x07] <- 0xF8uy
        io[0x0F] <- 0xE1uy
        io[0x10] <- 0x80uy
        io[0x11] <- 0xBFuy
        io[0x12] <- 0xF3uy
        io[0x13] <- 0xFFuy
        io[0x14] <- 0xBFuy
        io[0x16] <- 0x3Fuy
        io[0x18] <- 0xFFuy
        io[0x19] <- 0xBFuy
        io[0x1A] <- 0x7Fuy
        io[0x1B] <- 0xFFuy
        io[0x1C] <- 0x9Fuy
        io[0x1D] <- 0xFFuy
        io[0x1E] <- 0xBFuy
        io[0x20] <- 0xFFuy
        io[0x23] <- 0xBFuy
        io[0x24] <- 0x77uy
        io[0x25] <- 0xF3uy
        io[0x26] <- 0xF1uy
        io[0x40] <- 0x91uy
        io[0x41] <- 0x80uy
        io[0x46] <- 0xFFuy
        io[0x47] <- 0xFCuy
        io[0x48] <- 0xFFuy
        io[0x49] <- 0xFFuy
        io[InternalStateSignatureIndex] <- InternalStateSignature
        io[TimerReloadMarkerIndex] <- 0uy
        io[OamDmaProgressIndex] <- 0xFFuy

        match mode with
        | Hardware.Dmg -> ()
        | Hardware.CgbCompatibility
        | Hardware.Cgb ->
            io[0x4D] <- 0x7Euy
            io[0x4F] <- 0xFEuy
            io[0x51] <- 0xFFuy
            io[0x52] <- 0xFFuy
            io[0x53] <- 0xFFuy
            io[0x54] <- 0xFFuy
            io[0x55] <- 0xFFuy
            io[0x68] <- 0xC0uy
            io[0x6A] <- 0xC0uy
            io[0x6C] <- 0xFEuy
            io[0x70] <- 0xF8uy

        io

    let private powerOnIo () =
        let io = Array.zeroCreate<byte> IoSize
        io[InternalStateSignatureIndex] <- InternalStateSignature
        io[TimerReloadMarkerIndex] <- 0uy
        io[OamDmaProgressIndex] <- 0xFFuy
        io

    let private modeForCartridge cartridge =
        match (CartridgeMemory.header cartridge).CgbSupport with
        | Cartridge.DmgOnly -> Hardware.Dmg
        | Cartridge.CgbEnhanced
        | Cartridge.CgbOnly -> Hardware.Cgb

    let private createMemory cartridge mode bootRom io =
        { Cold =
            { Cart = cartridge
              GameMode = mode
              Boot = bootRom
              VramData = Array.zeroCreate<byte> VramSize
              WramData = Array.zeroCreate<byte> WramSize
              OamData = Array.zeroCreate<byte> OamSize
              IoData = io mode
              HramData = Array.zeroCreate<byte> HramSize
              VramBankIndex = 0
              WramBankIndex = 1
              BgPaletteData = Array.zeroCreate<byte> 64
              ObjPaletteData = Array.zeroCreate<byte> 64
              IsDoubleSpeed = false
              SpeedSwitchArmed = false
              JoypadState = Joypad.initial }
          HdmaSource = 0us
          HdmaDestination = 0us
          HdmaRemaining = 0
          HdmaActive = false
          Timer = Timer.initial
          Lcd = Lcd.initial
          Apu = Apu.initial
          PendingApuCycles = 0
          InterruptEnable = 0uy }

    /// Creates reset bus state after the built-in boot sequence has completed.
    let create cartridge =
        createMemory cartridge (modeForCartridge cartridge) None postBootIo

    /// Creates DMG power-on bus state with a 256-byte boot ROM mapped.
    let createWithDmgBootRom (bootRom: byte[]) cartridge =
        if isNull bootRom then
            Error "DMG boot ROM data is null."
        elif bootRom.Length <> 256 then
            Error $"DMG boot ROM size mismatch: expected 256 bytes, got {bootRom.Length} bytes."
        elif modeForCartridge cartridge <> Hardware.Dmg then
            Error "DMG boot ROM can only be used with a DMG-only cartridge."
        else
            let bytes = Array.copy bootRom
            let sha256 = SHA256.HashData bytes |> Convert.ToHexString

            Ok(
                createMemory
                    cartridge
                    Hardware.Dmg
                    (Some
                        { Kind = Dmg
                          Bytes = bytes
                          Sha256 = sha256
                          Enabled = true })
                    (fun _ -> powerOnIo ())
            )

    /// Creates CGB power-on bus state with a 2304-byte boot ROM mapped.
    let createWithCgbBootRom (bootRom: byte[]) cartridge =
        if isNull bootRom then
            Error "CGB boot ROM data is null."
        elif bootRom.Length <> 2304 then
            Error $"CGB boot ROM size mismatch: expected 2304 bytes, got {bootRom.Length} bytes."
        else
            let bytes = Array.copy bootRom
            let sha256 = SHA256.HashData bytes |> Convert.ToHexString

            Ok(
                createMemory
                    cartridge
                    Hardware.Cgb
                    (Some
                        { Kind = Cgb
                          Bytes = bytes
                          Sha256 = sha256
                          Enabled = true })
                    (fun _ -> powerOnIo ())
            )

    let private synchronizeApu memory =
        if memory.PendingApuCycles > 0 then
            if memory.Cold.IoData[0x26] &&& 0x80uy <> 0uy then
                memory.Apu <- Apu.tick memory.PendingApuCycles memory.Cold.IoData memory.Apu
                memory.Cold.IoData[0x26] <- Apu.statusRegister memory.Cold.IoData memory.Apu

            memory.PendingApuCycles <- 0

        memory

    module private MemorySnapshot =
        let private validateArray name expected (bytes: byte[]) =
            if isNull bytes then
                Error $"{name} is null."
            elif bytes.Length <> expected then
                Error $"{name} size mismatch: expected {expected} bytes, got {bytes.Length} bytes."
            else
                Ok()

        let capture (memory: Memory) : Snapshot =
            synchronizeApu memory |> ignore

            { CartridgeSnapshot = CartridgeMemory.snapshot memory.Cold.Cart
              ModeSnapshot = memory.Cold.GameMode
              BootRomEnabledSnapshot = memory.Cold.Boot |> Option.exists (fun bootRom -> bootRom.Enabled)
              BootRomSha256Snapshot = memory.Cold.Boot |> Option.map (fun bootRom -> bootRom.Sha256)
              VramSnapshot = Array.copy memory.Cold.VramData
              WramSnapshot = Array.copy memory.Cold.WramData
              OamSnapshot = Array.copy memory.Cold.OamData
              IoSnapshot = Array.copy memory.Cold.IoData
              HramSnapshot = Array.copy memory.Cold.HramData
              VramBankSnapshot = memory.Cold.VramBankIndex
              WramBankSnapshot = memory.Cold.WramBankIndex
              BgPaletteRamSnapshot = Array.copy memory.Cold.BgPaletteData
              ObjPaletteRamSnapshot = Array.copy memory.Cold.ObjPaletteData
              DoubleSpeedSnapshot = memory.Cold.IsDoubleSpeed
              SpeedSwitchPreparedSnapshot = memory.Cold.SpeedSwitchArmed
              HdmaSourceSnapshot = memory.HdmaSource
              HdmaDestinationSnapshot = memory.HdmaDestination
              HdmaRemainingSnapshot = memory.HdmaRemaining
              HdmaActiveSnapshot = memory.HdmaActive
              TimerSnapshot = memory.Timer
              LcdSnapshot = memory.Lcd
              JoypadSnapshot = memory.Cold.JoypadState
              ApuSnapshot = Apu.snapshot memory.Apu
              InterruptEnableSnapshot = memory.InterruptEnable }

        let private restoreIoSnapshot (snapshot: Snapshot) =
            let io = Array.copy snapshot.IoSnapshot

            if io[InternalStateSignatureIndex] <> InternalStateSignature then
                io[OamDmaProgressIndex] <- 0xFFuy

            io[InternalStateSignatureIndex] <- InternalStateSignature
            io[TimerReloadMarkerIndex] <- 0uy
            io

        let restore (snapshot: Snapshot) (current: Memory) =
            validateArray "VRAM" VramSize snapshot.VramSnapshot
            |> Result.bind (fun () -> validateArray "WRAM" WramSize snapshot.WramSnapshot)
            |> Result.bind (fun () -> validateArray "OAM" OamSize snapshot.OamSnapshot)
            |> Result.bind (fun () -> validateArray "IO" IoSize snapshot.IoSnapshot)
            |> Result.bind (fun () -> validateArray "HRAM" HramSize snapshot.HramSnapshot)
            |> Result.bind (fun () -> validateArray "CGB background palette RAM" 64 snapshot.BgPaletteRamSnapshot)
            |> Result.bind (fun () -> validateArray "CGB object palette RAM" 64 snapshot.ObjPaletteRamSnapshot)
            |> Result.bind (fun () ->
                if snapshot.BootRomEnabledSnapshot then
                    match current.Cold.Boot, snapshot.BootRomSha256Snapshot with
                    | Some bootRom, Some expected when bootRom.Sha256 = expected -> Ok()
                    | Some bootRom, Some expected ->
                        Error
                            $"Boot ROM identity mismatch: save state requires {expected}, current boot ROM is {bootRom.Sha256}."
                    | None, Some expected -> Error $"Boot ROM required by save state is unavailable: {expected}."
                    | _, None -> Error "Save state has an enabled boot ROM without an identity."
                else
                    Ok())
            |> Result.bind (fun () -> CartridgeMemory.restoreSnapshot snapshot.CartridgeSnapshot current.Cold.Cart)
            |> Result.map (fun cartridge ->
                let bootRom =
                    if snapshot.BootRomEnabledSnapshot then
                        current.Cold.Boot
                    else
                        current.Cold.Boot
                        |> Option.filter (fun value -> snapshot.BootRomSha256Snapshot = Some value.Sha256)
                        |> Option.map (fun value -> { value with Enabled = false })

                { Cold =
                    { Cart = cartridge
                      GameMode = snapshot.ModeSnapshot
                      Boot = bootRom
                      VramData = Array.copy snapshot.VramSnapshot
                      WramData = Array.copy snapshot.WramSnapshot
                      OamData = Array.copy snapshot.OamSnapshot
                      IoData = restoreIoSnapshot snapshot
                      HramData = Array.copy snapshot.HramSnapshot
                      VramBankIndex = snapshot.VramBankSnapshot &&& 0x01
                      WramBankIndex =
                        if snapshot.WramBankSnapshot = 0 then
                            1
                        else
                            snapshot.WramBankSnapshot &&& 0x07
                      BgPaletteData = Array.copy snapshot.BgPaletteRamSnapshot
                      ObjPaletteData = Array.copy snapshot.ObjPaletteRamSnapshot
                      IsDoubleSpeed = snapshot.DoubleSpeedSnapshot
                      SpeedSwitchArmed = snapshot.SpeedSwitchPreparedSnapshot
                      JoypadState = snapshot.JoypadSnapshot }
                  HdmaSource = snapshot.HdmaSourceSnapshot
                  HdmaDestination = snapshot.HdmaDestinationSnapshot
                  HdmaRemaining = max 0 snapshot.HdmaRemainingSnapshot
                  HdmaActive = snapshot.HdmaActiveSnapshot
                  Timer = snapshot.TimerSnapshot
                  Lcd = snapshot.LcdSnapshot
                  Apu = Apu.restore snapshot.ApuSnapshot
                  PendingApuCycles = 0
                  InterruptEnable = snapshot.InterruptEnableSnapshot })

    let internal snapshot memory = MemorySnapshot.capture memory

    let internal restoreSnapshot snapshot current = MemorySnapshot.restore snapshot current

    let private unusableRead = 0xFFuy

    let private lcdEnabled memory =
        memory.Cold.IoData[0x40] &&& 0x80uy <> 0uy

    /// Returns the loaded cartridge state.
    let cartridge memory = memory.Cold.Cart

    /// Returns the current joypad state.
    let joypad memory = memory.Cold.JoypadState

    /// Returns the active hardware compatibility mode.
    let mode memory = memory.Cold.GameMode

    /// Returns whether CGB palette RAM supplies the displayed colors.
    let usesColorPalettes memory =
        memory.Cold.GameMode = Hardware.Cgb
        || memory.Cold.GameMode = Hardware.CgbCompatibility

    /// Returns whether the boot ROM is still mapped into the CPU address space.
    let isBootRomEnabled memory =
        memory.Cold.Boot |> Option.exists (fun bootRom -> bootRom.Enabled)

    /// Returns the SHA-256 identity of the attached boot ROM, when present.
    let bootRomSha256 memory =
        memory.Cold.Boot |> Option.map (fun bootRom -> bootRom.Sha256)

    let internal hardwareCyclesForCpuCycles cycles memory =
        if memory.Cold.IsDoubleSpeed then cycles / 2 else cycles

    /// Replaces cartridge state while preserving all other bus state.
    let withCartridge cartridge memory =
        { memory with
            Cold = { memory.Cold with Cart = cartridge } }

    let internal lcdState memory = memory.Lcd

    let internal interruptEnable memory = memory.InterruptEnable

    let internal rawIoByte index memory = memory.Cold.IoData[index]

    let internal rawVramByte address memory =
        memory.Cold.VramData[memory.Cold.VramBankIndex * VramBankSize + address - 0x8000]

    let internal rawVramBankByte bank address memory =
        memory.Cold.VramData[(bank &&& 0x01) * VramBankSize + address - 0x8000]

    let internal rawOamByte index memory = memory.Cold.OamData[index]

    let internal rawBgPaletteByte index memory =
        memory.Cold.BgPaletteData[index &&& 0x3F]

    let internal rawObjPaletteByte index memory =
        memory.Cold.ObjPaletteData[index &&& 0x3F]

    let private readInspectionByte (address: uint32) memory =
        let readNativeAddress (nativeAddress: int) =
            match nativeAddress with
            | value when value <= 0x7FFF -> CartridgeMemory.readByte (uint16 value) memory.Cold.Cart
            | value when value >= 0x8000 && value <= 0x9FFF ->
                memory.Cold.VramData[memory.Cold.VramBankIndex * VramBankSize + value - 0x8000]
            | value when value >= 0xA000 && value <= 0xBFFF ->
                CartridgeMemory.readPhysicalRamByte 0 (value - 0xA000) memory.Cold.Cart
            | value when value >= 0xC000 && value <= 0xCFFF -> memory.Cold.WramData[value - 0xC000]
            // The RetroAchievements Game Boy map exposes bank 1 here even when
            // a different CGB WRAM bank is selected by SVBK.
            | value when value >= 0xD000 && value <= 0xDFFF -> memory.Cold.WramData[WramBankSize + value - 0xD000]
            | value when value >= 0xE000 && value <= 0xFDFF ->
                let mirrored = value - 0x2000

                if mirrored <= 0xCFFF then
                    memory.Cold.WramData[mirrored - 0xC000]
                else
                    memory.Cold.WramData[WramBankSize + mirrored - 0xD000]
            | value when value >= 0xFE00 && value <= 0xFE9F -> memory.Cold.OamData[value - 0xFE00]
            | value when value >= 0xFEA0 && value <= 0xFEFF -> 0xFFuy
            | 0xFF00 -> Joypad.readP1 memory.Cold.JoypadState
            | 0xFF04 -> Timer.div memory.Timer
            | 0xFF0F -> 0xE0uy ||| (memory.Cold.IoData[0x0F] &&& 0x1Fuy)
            | 0xFF41 ->
                let raw = memory.Cold.IoData[0x41] &&& 0xF8uy

                let coincidence =
                    if memory.Lcd.Line = memory.Cold.IoData[0x45] then
                        0x04uy
                    else
                        0uy

                raw ||| coincidence ||| Lcd.modeBits memory.Lcd.Mode
            | 0xFF44 -> memory.Lcd.Line
            | 0xFF4D when memory.Cold.GameMode = Hardware.Cgb ->
                0x7Euy
                ||| (if memory.Cold.IsDoubleSpeed then 0x80uy else 0uy)
                ||| (if memory.Cold.SpeedSwitchArmed then 0x01uy else 0uy)
            | 0xFF4F when memory.Cold.GameMode = Hardware.Cgb -> 0xFEuy ||| byte memory.Cold.VramBankIndex
            | 0xFF55 when memory.Cold.GameMode = Hardware.Cgb ->
                if memory.HdmaActive then
                    byte (memory.HdmaRemaining - 1)
                else
                    0xFFuy
            | 0xFF69 when memory.Cold.GameMode = Hardware.Cgb ->
                memory.Cold.BgPaletteData[int (memory.Cold.IoData[0x68] &&& 0x3Fuy)]
            | 0xFF6B when memory.Cold.GameMode = Hardware.Cgb ->
                memory.Cold.ObjPaletteData[int (memory.Cold.IoData[0x6A] &&& 0x3Fuy)]
            | 0xFF6C when memory.Cold.GameMode = Hardware.Cgb -> 0xFEuy ||| (memory.Cold.IoData[0x6C] &&& 0x01uy)
            | 0xFF70 when memory.Cold.GameMode = Hardware.Cgb -> 0xF8uy ||| byte memory.Cold.WramBankIndex
            | value when value >= 0xFF00 && value <= 0xFF7F -> memory.Cold.IoData[value - 0xFF00]
            | value when value >= 0xFF80 && value <= 0xFFFE -> memory.Cold.HramData[value - 0xFF80]
            | 0xFFFF -> memory.InterruptEnable
            | _ -> 0xFFuy

        if address <= 0xFFFFu then
            readNativeAddress (int address)
        elif address >= 0x10000u && address <= 0x15FFFu then
            if memory.Cold.GameMode = Hardware.Cgb then
                let offset = int (address - 0x10000u)
                let bank = 2 + offset / WramBankSize
                memory.Cold.WramData[bank * WramBankSize + offset % WramBankSize]
            else
                0xFFuy
        elif address >= 0x16000u && address <= 0x33FFFu then
            let offset = int (address - 0x16000u)
            let bank = 1 + offset / 0x2000
            CartridgeMemory.readPhysicalRamByte bank (offset % 0x2000) memory.Cold.Cart
        else
            0xFFuy

    /// Copies bytes from the side-effect-free debugger/achievement memory map.
    /// Returns the number of bytes copied before the buffer or mapped range ends.
    let readInspectionMemory address (buffer: byte[]) bufferOffset count memory =
        if
            isNull buffer
            || bufferOffset < 0
            || count < 0
            || bufferOffset > buffer.Length
            || count > buffer.Length - bufferOffset
            || address > 0x33FFFu
        then
            0
        else
            let available = int (0x34000u - address)
            let copied = min count available

            for index = 0 to copied - 1 do
                buffer[bufferOffset + index] <- readInspectionByte (address + uint32 index) memory

            copied

    /// Copies all audio samples currently waiting on the bus.
    let pendingAudioSamples memory =
        synchronizeApu memory |> ignore
        Apu.pendingSamples memory.Apu

    let internal drainAudioSamples memory =
        synchronizeApu memory |> ignore

        Apu.pendingSamples memory.Apu,
        { memory with
            Apu = Apu.clearPendingSamples memory.Apu
            PendingApuCycles = 0 }

    /// Returns bus state with one I/O byte replaced.
    let withIoByte index value memory =
        let next = Array.copy memory.Cold.IoData
        next[index] <- value

        { memory with
            Cold = { memory.Cold with IoData = next } }

    /// Returns bus state with one byte in the selected VRAM bank replaced.
    let withVramByte address value memory =
        let next = Array.copy memory.Cold.VramData
        next[memory.Cold.VramBankIndex * VramBankSize + address - 0x8000] <- value

        { memory with
            Cold = { memory.Cold with VramData = next } }

    /// Returns bus state with one byte in an explicit VRAM bank replaced.
    let withVramBankByte bank address value memory =
        let next = Array.copy memory.Cold.VramData
        next[(bank &&& 0x01) * VramBankSize + address - 0x8000] <- value

        { memory with
            Cold = { memory.Cold with VramData = next } }

    /// Returns bus state with one object attribute memory byte replaced.
    let withOamByte index value memory =
        let next = Array.copy memory.Cold.OamData
        next[index] <- value

        { memory with
            Cold = { memory.Cold with OamData = next } }

    let private vramBlocked memory =
        lcdEnabled memory && memory.Lcd.Mode = Lcd.Transfer

    let private oamBlocked memory =
        lcdEnabled memory
        && match memory.Lcd.Mode with
           | Lcd.HBlank
           | Lcd.VBlank -> false
           | _ -> true

    module private IoRegisters =
        let lcdStatus memory (lcd: Lcd.State) =
            let raw = memory.Cold.IoData[0x41] &&& 0xF8uy
            let coincidence = if lcd.Line = memory.Cold.IoData[0x45] then 0x04uy else 0uy

            raw ||| coincidence ||| Lcd.modeBits lcd.Mode

        // STAT register value and interrupt signal in one pass; the bus
        // needs both on every machine cycle.
        let lcdStatusAndSignal (memory: Memory) (lcd: Lcd.State) =
            let statRegister = memory.Cold.IoData[0x41] &&& 0xF8uy
            let coincidence = lcd.Line = memory.Cold.IoData[0x45]

            let status =
                statRegister ||| (if coincidence then 0x04uy else 0uy) ||| Lcd.modeBits lcd.Mode

            let modeSelected =
                match lcd.Mode with
                | Lcd.HBlank -> statRegister &&& 0x08uy <> 0uy
                | Lcd.VBlank -> statRegister &&& 0x10uy <> 0uy
                | Lcd.OamSearch -> statRegister &&& 0x20uy <> 0uy
                | Lcd.Transfer -> false

            let signal = (statRegister &&& 0x40uy <> 0uy && coincidence) || modeSelected
            struct (status, signal)

        let writeApu address value memory =
            let wasApuPowered = memory.Cold.IoData[0x26] &&& 0x80uy <> 0uy

            let nextIo, apu =
                Apu.writeRegister (address - 0xFF00) value memory.Cold.IoData memory.Apu

            let isApuPowered = nextIo[0x26] &&& 0x80uy <> 0uy
            let dividerApuBitHigh = memory.Timer.Divider &&& 0x1000us <> 0us

            let apu =
                if address = 0xFF26 && not wasApuPowered && isApuPowered && dividerApuBitHigh then
                    Apu.skipNextFrameSequencerClock apu
                else
                    apu

            { memory with
                Cold = { memory.Cold with IoData = nextIo }
                Apu = apu }

    module private CgbMemory =
        let isCgb memory = memory.Cold.GameMode = Hardware.Cgb

        let selectedWramBank memory =
            if isCgb memory then memory.Cold.WramBankIndex else 1

        let wramOffset address memory =
            match address with
            | value when value >= 0xC000 && value <= 0xCFFF -> value - 0xC000
            | value when value >= 0xD000 && value <= 0xDFFF -> selectedWramBank memory * WramBankSize + value - 0xD000
            | value when value >= 0xE000 && value <= 0xEFFF -> value - 0xE000
            | value -> selectedWramBank memory * WramBankSize + value - 0xF000

        let paletteRead paletteRegister (paletteRam: byte[]) =
            let index = int (paletteRegister &&& 0x3Fuy)
            paletteRam[index]

        // Palette RAM is mutated in place like the other bus byte arrays.
        let paletteWrite indexRegister value (paletteRam: byte[]) =
            let index = int (indexRegister &&& 0x3Fuy)
            paletteRam[index] <- value
            paletteRam

        let incrementPaletteIndex indexRegister =
            if indexRegister &&& 0x80uy = 0uy then
                indexRegister
            else
                (indexRegister &&& 0x80uy) ||| 0x40uy ||| ((indexRegister + 1uy) &&& 0x3Fuy)

    module private Hdma =
        let private readByte address memory =
            let address = int address

            match address with
            | value when value <= 0x7FFF -> CartridgeMemory.readByte (uint16 value) memory.Cold.Cart
            | value when value >= 0x8000 && value <= 0x9FFF ->
                memory.Cold.VramData[memory.Cold.VramBankIndex * VramBankSize + value - 0x8000]
            | value when value >= 0xA000 && value <= 0xBFFF -> CartridgeMemory.readByte (uint16 value) memory.Cold.Cart
            | value when value >= 0xC000 && value <= 0xDFFF -> memory.Cold.WramData[CgbMemory.wramOffset value memory]
            | value when value >= 0xE000 && value <= 0xFDFF -> memory.Cold.WramData[CgbMemory.wramOffset value memory]
            | _ -> 0xFFuy

        let copyBlock source destination memory =
            for offset in 0..0x0F do
                let value = readByte (source + uint16 offset) memory

                memory.Cold.VramData[memory.Cold.VramBankIndex * VramBankSize + int destination - 0x8000 + offset] <-
                    value

            memory

        let runGeneral memory =
            let mutable current = memory
            let mutable source = memory.HdmaSource
            let mutable destination = memory.HdmaDestination

            for _ in 1 .. memory.HdmaRemaining do
                current <- copyBlock source destination current
                source <- source + 0x10us
                destination <- 0x8000us + ((destination + 0x10us - 0x8000us) &&& 0x1FF0us)

            current.Cold.IoData[0x55] <- 0xFFuy

            { current with
                HdmaSource = source
                HdmaDestination = destination
                HdmaRemaining = 0
                HdmaActive = false }

    // Written as a direct match so the common no-boot-ROM read path does not
    // allocate a closure for Option.bind on every bus read.
    let private tryReadBootRom address memory =
        match memory.Cold.Boot with
        | Some bootRom when bootRom.Enabled ->
            match bootRom.Kind with
            | Dmg when address <= 0x00FF -> Some bootRom.Bytes[address]
            | Cgb when address <= 0x00FF || (address >= 0x0200 && address <= 0x08FF) -> Some bootRom.Bytes[address]
            | _ -> None
        | _ -> None

    /// Reads one byte through the CPU-visible memory map.
    let readByte (address: uint16) memory =
        if address >= 0xFF10us && address <= 0xFF3Fus then
            synchronizeApu memory |> ignore

        let address = int address

        match tryReadBootRom address memory with
        | Some value -> value
        | None ->
            match address with
            | value when value <= 0x7FFF -> CartridgeMemory.readByte (uint16 value) memory.Cold.Cart
            | value when value >= 0x8000 && value <= 0x9FFF ->
                if vramBlocked memory then
                    unusableRead
                else
                    memory.Cold.VramData[memory.Cold.VramBankIndex * VramBankSize + value - 0x8000]
            | value when value >= 0xA000 && value <= 0xBFFF -> CartridgeMemory.readByte (uint16 value) memory.Cold.Cart
            | value when value >= 0xC000 && value <= 0xDFFF -> memory.Cold.WramData[CgbMemory.wramOffset value memory]
            | value when value >= 0xE000 && value <= 0xFDFF -> memory.Cold.WramData[CgbMemory.wramOffset value memory]
            | value when value >= 0xFE00 && value <= 0xFE9F ->
                if oamBlocked memory then
                    unusableRead
                else
                    memory.Cold.OamData[value - 0xFE00]
            | value when value >= 0xFEA0 && value <= 0xFEFF -> unusableRead
            | 0xFF00 -> Joypad.readP1 memory.Cold.JoypadState
            | 0xFF04 -> Timer.div memory.Timer
            | 0xFF0F -> 0xE0uy ||| (memory.Cold.IoData[0x0F] &&& 0x1Fuy)
            | 0xFF41 -> IoRegisters.lcdStatus memory memory.Lcd
            | 0xFF44 -> memory.Lcd.Line
            | 0xFF4D when CgbMemory.isCgb memory ->
                0x7Euy
                ||| (if memory.Cold.IsDoubleSpeed then 0x80uy else 0uy)
                ||| (if memory.Cold.SpeedSwitchArmed then 0x01uy else 0uy)
            | 0xFF4F when CgbMemory.isCgb memory -> 0xFEuy ||| byte memory.Cold.VramBankIndex
            | 0xFF55 when CgbMemory.isCgb memory ->
                if memory.HdmaActive then
                    byte (memory.HdmaRemaining - 1)
                else
                    0xFFuy
            | 0xFF69 when CgbMemory.isCgb memory ->
                CgbMemory.paletteRead memory.Cold.IoData[0x68] memory.Cold.BgPaletteData
            | 0xFF6B when CgbMemory.isCgb memory ->
                CgbMemory.paletteRead memory.Cold.IoData[0x6A] memory.Cold.ObjPaletteData
            | 0xFF6C when CgbMemory.isCgb memory -> 0xFEuy ||| (memory.Cold.IoData[0x6C] &&& 0x01uy)
            | 0xFF70 when CgbMemory.isCgb memory -> 0xF8uy ||| byte memory.Cold.WramBankIndex
            | 0xFF7D
            | 0xFF7E
            | 0xFF7F -> unusableRead
            | value when value >= 0xFF00 && value <= 0xFF7F -> memory.Cold.IoData[value - 0xFF00]
            | value when value >= 0xFF80 && value <= 0xFFFE -> memory.Cold.HramData[value - 0xFF80]
            | 0xFFFF -> memory.InterruptEnable
            | _ -> unusableRead

    let private oamDmaActive memory =
        memory.Cold.IoData[OamDmaProgressIndex] <> 0xFFuy

    /// Reads one byte through the CPU bus, including OAM DMA access restrictions.
    let internal cpuReadByte address memory =
        if oamDmaActive memory && address >= 0xFE00us && address <= 0xFE9Fus then
            unusableRead
        else
            readByte address memory

    /// Writes one byte through the CPU-visible memory map.
    let writeByte (address: uint16) (value: byte) memory =
        if address = 0xFF04us || (address >= 0xFF10us && address <= 0xFF3Fus) then
            synchronizeApu memory |> ignore

        let address = int address

        match address with
        | addr when addr <= 0x7FFF ->
            { memory with
                Cold =
                    { memory.Cold with
                        Cart = CartridgeMemory.writeByte (uint16 addr) value memory.Cold.Cart } }
        | addr when addr >= 0x8000 && addr <= 0x9FFF ->
            if vramBlocked memory then
                memory
            else
                memory.Cold.VramData[memory.Cold.VramBankIndex * VramBankSize + addr - 0x8000] <- value
                memory
        | addr when addr >= 0xA000 && addr <= 0xBFFF ->
            { memory with
                Cold =
                    { memory.Cold with
                        Cart = CartridgeMemory.writeByte (uint16 addr) value memory.Cold.Cart } }
        | addr when addr >= 0xC000 && addr <= 0xDFFF ->
            memory.Cold.WramData[CgbMemory.wramOffset addr memory] <- value
            memory
        | addr when addr >= 0xE000 && addr <= 0xFDFF ->
            memory.Cold.WramData[CgbMemory.wramOffset addr memory] <- value
            memory
        | addr when addr >= 0xFE00 && addr <= 0xFE9F ->
            if oamBlocked memory then
                memory
            else
                memory.Cold.OamData[addr - 0xFE00] <- value
                memory
        | addr when addr >= 0xFEA0 && addr <= 0xFEFF -> memory
        | 0xFF00 ->
            { memory with
                Cold =
                    { memory.Cold with
                        JoypadState = Joypad.writeP1 value memory.Cold.JoypadState } }
        | 0xFF04 ->
            let registers: Timer.Registers =
                { Div = Timer.div memory.Timer
                  Tima = memory.Cold.IoData[0x05]
                  Tma = memory.Cold.IoData[0x06]
                  Tac = memory.Cold.IoData[0x07]
                  InterruptFlags = memory.Cold.IoData[0x0F] }

            let timerResult = Timer.resetDiv memory.Timer registers
            let apu = Apu.resetDiv memory.Timer.Divider memory.Cold.IoData memory.Apu
            memory.Cold.IoData[0x04] <- timerResult.Registers.Div
            memory.Cold.IoData[0x05] <- timerResult.Registers.Tima
            memory.Cold.IoData[0x0F] <- timerResult.Registers.InterruptFlags
            memory.Cold.IoData[0x26] <- Apu.statusRegister memory.Cold.IoData apu

            { memory with
                Timer = timerResult.State
                Apu = apu }
        | 0xFF05 ->
            if memory.Cold.IoData[TimerReloadMarkerIndex] <> 0uy then
                memory
            else
                let registers: Timer.Registers =
                    { Div = Timer.div memory.Timer
                      Tima = memory.Cold.IoData[0x05]
                      Tma = memory.Cold.IoData[0x06]
                      Tac = memory.Cold.IoData[0x07]
                      InterruptFlags = memory.Cold.IoData[0x0F] }

                let result = Timer.writeTima value memory.Timer registers
                memory.Cold.IoData[0x05] <- result.Registers.Tima
                { memory with Timer = result.State }
        | 0xFF06 ->
            memory.Cold.IoData[0x06] <- value

            if memory.Cold.IoData[TimerReloadMarkerIndex] <> 0uy then
                memory.Cold.IoData[0x05] <- value

            memory
        | 0xFF07 ->
            let registers: Timer.Registers =
                { Div = Timer.div memory.Timer
                  Tima = memory.Cold.IoData[0x05]
                  Tma = memory.Cold.IoData[0x06]
                  Tac = memory.Cold.IoData[0x07]
                  InterruptFlags = memory.Cold.IoData[0x0F] }

            let result = Timer.writeTac value memory.Timer registers
            memory.Cold.IoData[0x05] <- result.Registers.Tima
            memory.Cold.IoData[0x07] <- result.Registers.Tac
            { memory with Timer = result.State }
        | 0xFF0F ->
            memory.Cold.IoData[0x0F] <- value &&& 0x1Fuy
            memory
        | 0xFF41 ->
            memory.Cold.IoData[0x41] <- value &&& 0xF8uy
            memory
        | 0xFF44 ->
            memory.Cold.IoData[0x44] <- 0uy

            { memory with
                Lcd = Lcd.resetLine memory.Lcd }
        | 0xFF4C when CgbMemory.isCgb memory && isBootRomEnabled memory ->
            memory.Cold.IoData[0x4C] <- value
            memory
        | 0xFF50 ->
            if value = 0uy then
                memory
            else
                memory.Cold.IoData[0x50] <- value

                { memory with
                    Cold =
                        { memory.Cold with
                            GameMode =
                                if
                                    CgbMemory.isCgb memory
                                    && isBootRomEnabled memory
                                    && memory.Cold.IoData[0x4C] &&& 0x04uy <> 0uy
                                    && (CartridgeMemory.header memory.Cold.Cart).CgbSupport = Cartridge.DmgOnly
                                then
                                    Hardware.CgbCompatibility
                                else
                                    memory.Cold.GameMode
                            Boot = memory.Cold.Boot |> Option.map (fun bootRom -> { bootRom with Enabled = false }) } }
        | 0xFF46 ->
            memory.Cold.IoData[0x46] <- value
            memory.Cold.IoData[OamDmaProgressIndex] <- 0xFDuy
            memory
        | 0xFF4D when CgbMemory.isCgb memory ->
            memory.Cold.IoData[0x4D] <- 0x7Euy ||| (value &&& 0x01uy)

            { memory with
                Cold =
                    { memory.Cold with
                        SpeedSwitchArmed = value &&& 0x01uy <> 0uy } }
        | 0xFF4F when CgbMemory.isCgb memory ->
            memory.Cold.IoData[0x4F] <- 0xFEuy ||| (value &&& 0x01uy)

            { memory with
                Cold =
                    { memory.Cold with
                        VramBankIndex = int (value &&& 0x01uy) } }
        | 0xFF51 when CgbMemory.isCgb memory ->
            memory.Cold.IoData[0x51] <- value

            { memory with
                HdmaSource = (uint16 value <<< 8) ||| (memory.HdmaSource &&& 0x00F0us) }
        | 0xFF52 when CgbMemory.isCgb memory ->
            let source = (memory.HdmaSource &&& 0xFF00us) ||| (uint16 (value &&& 0xF0uy))
            memory.Cold.IoData[0x52] <- value &&& 0xF0uy
            { memory with HdmaSource = source }
        | 0xFF53 when CgbMemory.isCgb memory ->
            let destination =
                0x8000us
                ||| ((uint16 (value &&& 0x1Fuy)) <<< 8)
                ||| (memory.HdmaDestination &&& 0x00F0us)

            memory.Cold.IoData[0x53] <- value &&& 0x1Fuy

            { memory with
                HdmaDestination = destination }
        | 0xFF54 when CgbMemory.isCgb memory ->
            let destination =
                0x8000us ||| (memory.HdmaDestination &&& 0x1F00us) ||| uint16 (value &&& 0xF0uy)

            memory.Cold.IoData[0x54] <- value &&& 0xF0uy

            { memory with
                HdmaDestination = destination }
        | 0xFF55 when CgbMemory.isCgb memory ->
            if memory.HdmaActive && value &&& 0x80uy = 0uy then
                memory.Cold.IoData[0x55] <- byte (memory.HdmaRemaining - 1) ||| 0x80uy
                { memory with HdmaActive = false }
            else
                let length = int (value &&& 0x7Fuy) + 1
                memory.Cold.IoData[0x55] <- value &&& 0x7Fuy

                let next =
                    { memory with
                        HdmaRemaining = length
                        HdmaActive = value &&& 0x80uy <> 0uy }

                if next.HdmaActive then next else Hdma.runGeneral next
        | 0xFF68 when CgbMemory.isCgb memory ->
            memory.Cold.IoData[0x68] <- value ||| 0x40uy
            memory
        | 0xFF69 when CgbMemory.isCgb memory ->
            CgbMemory.paletteWrite memory.Cold.IoData[0x68] value memory.Cold.BgPaletteData
            |> ignore

            memory.Cold.IoData[0x68] <- CgbMemory.incrementPaletteIndex memory.Cold.IoData[0x68]
            memory
        | 0xFF6A when CgbMemory.isCgb memory ->
            memory.Cold.IoData[0x6A] <- value ||| 0x40uy
            memory
        | 0xFF6B when CgbMemory.isCgb memory ->
            CgbMemory.paletteWrite memory.Cold.IoData[0x6A] value memory.Cold.ObjPaletteData
            |> ignore

            memory.Cold.IoData[0x6A] <- CgbMemory.incrementPaletteIndex memory.Cold.IoData[0x6A]
            memory
        | 0xFF6C when CgbMemory.isCgb memory ->
            memory.Cold.IoData[0x6C] <- 0xFEuy ||| (value &&& 0x01uy)
            memory
        | 0xFF70 when CgbMemory.isCgb memory ->
            let bank = int (value &&& 0x07uy)
            let bank = if bank = 0 then 1 else bank
            memory.Cold.IoData[0x70] <- 0xF8uy ||| byte bank

            { memory with
                Cold =
                    { memory.Cold with
                        WramBankIndex = bank } }
        | 0xFF7D
        | 0xFF7E
        | 0xFF7F -> memory
        | addr when addr >= 0xFF10 && addr <= 0xFF26 -> IoRegisters.writeApu addr value memory
        | addr when addr >= 0xFF00 && addr <= 0xFF7F ->
            memory.Cold.IoData[addr - 0xFF00] <- value
            memory
        | addr when addr >= 0xFF80 && addr <= 0xFFFE ->
            memory.Cold.HramData[addr - 0xFF80] <- value
            memory
        | 0xFFFF -> { memory with InterruptEnable = value }
        | _ -> memory

    /// Writes one byte through the CPU bus, including OAM DMA access restrictions.
    let internal cpuWriteByte address value memory =
        if oamDmaActive memory && address >= 0xFE00us && address <= 0xFE9Fus then
            memory
        else
            writeByte address value memory

    let private advanceCpuClockedDevices cycles memory =
        let hardwareCycles = hardwareCyclesForCpuCycles cycles memory

        if oamDmaActive memory then
            let transfers = max 1 (hardwareCycles / 4)
            let sourceBase = uint16 memory.Cold.IoData[0x46] <<< 8
            let mutable progress = memory.Cold.IoData[OamDmaProgressIndex]

            for _ in 1..transfers do
                if progress = 0xFDuy then
                    progress <- 0xFEuy
                elif progress = 0xFEuy then
                    progress <- 0uy
                elif progress < byte OamSize then
                    memory.Cold.OamData[int progress] <- readByte (sourceBase + uint16 progress) memory
                    progress <- progress + 1uy

            memory.Cold.IoData[OamDmaProgressIndex] <- if progress = byte OamSize then 0xFFuy else progress

        let registers: Timer.Registers =
            { Div = Timer.div memory.Timer
              Tima = memory.Cold.IoData[0x05]
              Tma = memory.Cold.IoData[0x06]
              Tac = memory.Cold.IoData[0x07]
              InterruptFlags = 0xE0uy ||| memory.Cold.IoData[0x0F] }

        let struct (timerResult, timerReloaded) =
            Timer.tickWithReload cycles memory.Timer registers

        memory.Cold.IoData[TimerReloadMarkerIndex] <- if timerReloaded then 1uy else 0uy

        let isLcdEnabled = lcdEnabled memory

        let lcd =
            if isLcdEnabled then
                Lcd.tick hardwareCycles memory.Lcd
            else
                Lcd.disabled memory.Lcd

        let mutable interruptFlags =
            if isLcdEnabled && memory.Lcd.Line <> 144uy && lcd.Line = 144uy then
                Interrupt.request Interrupt.VBlankBit timerResult.Registers.InterruptFlags
            else
                timerResult.Registers.InterruptFlags

        let struct (lcdStatus, statSignalRaw) = IoRegisters.lcdStatusAndSignal memory lcd
        let statSignal = isLcdEnabled && statSignalRaw

        if statSignal && not memory.Lcd.StatSignal then
            interruptFlags <- Interrupt.request Interrupt.LcdStatBit interruptFlags

        memory.Cold.IoData[0x04] <- timerResult.Registers.Div
        memory.Cold.IoData[0x05] <- timerResult.Registers.Tima
        // TMA/TAC are inputs to the timer tick and unchanged by it, so they
        // are not written back.
        memory.Cold.IoData[0x0F] <- interruptFlags
        memory.Cold.IoData[0x41] <- lcdStatus
        memory.Cold.IoData[0x44] <- lcd.Line

        let previousLcdMode = memory.Lcd.Mode
        memory.Timer <- timerResult.State
        memory.Lcd <- { lcd with StatSignal = statSignal }

        if memory.HdmaActive && lcd.Mode = Lcd.HBlank && previousLcdMode <> Lcd.HBlank then
            Hdma.copyBlock memory.HdmaSource memory.HdmaDestination memory |> ignore
            let remaining = memory.HdmaRemaining - 1
            let source = memory.HdmaSource + 0x10us

            let destination =
                0x8000us + ((memory.HdmaDestination + 0x10us - 0x8000us) &&& 0x1FF0us)

            memory.Cold.IoData[0x55] <- if remaining = 0 then 0xFFuy else byte (remaining - 1)
            memory.HdmaSource <- source
            memory.HdmaDestination <- destination
            memory.HdmaRemaining <- remaining
            memory.HdmaActive <- remaining > 0

        hardwareCycles

    let internal beginCpuStep memory = { memory with Timer = memory.Timer }

    let internal tickCpuMachineCycle memory =
        let hardwareCycles = advanceCpuClockedDevices 4 memory

        if memory.Cold.IoData[0x26] &&& 0x80uy = 0uy then
            memory.PendingApuCycles <- 0
        else
            memory.PendingApuCycles <- memory.PendingApuCycles + hardwareCycles

    /// Advances all bus-owned hardware by the specified CPU cycles.
    let tick cycles memory =
        let next = { memory with Timer = memory.Timer }
        synchronizeApu next |> ignore
        advanceCpuClockedDevices cycles next |> ignore

        next.PendingApuCycles <- hardwareCyclesForCpuCycles cycles next
        synchronizeApu next

    /// Executes the CGB speed-switch behavior associated with the STOP instruction.
    let stop memory =
        synchronizeApu memory |> ignore

        if CgbMemory.isCgb memory && memory.Cold.SpeedSwitchArmed then
            let nextDoubleSpeed = not memory.Cold.IsDoubleSpeed
            memory.Cold.IoData[0x4D] <- 0x7Euy ||| (if nextDoubleSpeed then 0x80uy else 0uy)

            { memory with
                Cold =
                    { memory.Cold with
                        IsDoubleSpeed = nextDoubleSpeed
                        SpeedSwitchArmed = false } }
        else
            memory

    /// Updates one joypad button and requests an interrupt on a new press.
    let setButton button pressed memory =
        let wasPressed = Set.contains button memory.Cold.JoypadState.Pressed
        let joypad = Joypad.setButton button pressed memory.Cold.JoypadState

        let next =
            { memory with
                Cold =
                    { memory.Cold with
                        JoypadState = joypad } }

        if pressed && not wasPressed then
            let flags = readByte 0xFF0Fus next |> Interrupt.request Interrupt.JoypadBit
            writeByte 0xFF0Fus flags next
        else
            next
