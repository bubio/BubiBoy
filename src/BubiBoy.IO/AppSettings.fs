namespace BubiBoy.IO

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json

module AppSettings =
    [<Literal>]
    let CurrentVersion = 9

    [<Literal>]
    let MaxRecentRoms = 10

    let KeyboardButtonOrder =
        [ "Right"; "Left"; "Up"; "Down"; "A"; "B"; "Select"; "Start" ]

    let defaultKeyboardMapping =
        [ "Right", "Right"
          "Left", "Left"
          "Up", "Up"
          "Down", "Down"
          "A", "Z"
          "B", "X"
          "Select", "Back"
          "Start", "Enter" ]
        |> Map.ofList

    let ControllerControlNames =
        [ "DPadUp"
          "DPadDown"
          "DPadLeft"
          "DPadRight"
          "South"
          "East"
          "West"
          "North"
          "Start"
          "Select"
          "LeftShoulder"
          "RightShoulder"
          "LeftTrigger"
          "RightTrigger"
          "LeftStickUp"
          "LeftStickDown"
          "LeftStickLeft"
          "LeftStickRight" ]

    let defaultControllerMapping =
        [ "Right", "DPadRight"
          "Left", "DPadLeft"
          "Up", "DPadUp"
          "Down", "DPadDown"
          "A", "South"
          "B", "East"
          "Select", "Select"
          "Start", "Start" ]
        |> Map.ofList

    type BootRomSelection =
        | Disabled
        | Automatic
        | Cgb
        | Dmg

    type VideoFilter =
        | Off
        | Smooth
        | Lcd

    [<CLIMutable>]
    type SettingsFile =
        { Version: int
          VolumePercent: int
          RecentRoms: string[]
          Scale: int
          ShowFullScreenInfo: bool
          VideoFilter: string
          BootRomSelection: string
          RetroAchievementsEnabled: bool
          RetroAchievementsHardcore: bool
          RetroAchievementsUsername: string
          KeyboardMapping: Dictionary<string, string>
          ControllerMapping: Dictionary<string, string> }

    type Settings =
        { VolumePercent: int
          RecentRoms: string list
          Scale: int
          ShowFullScreenInfo: bool
          VideoFilter: VideoFilter
          BootRomSelection: BootRomSelection
          RetroAchievementsEnabled: bool
          RetroAchievementsHardcore: bool
          RetroAchievementsUsername: string
          KeyboardMapping: Map<string, string>
          ControllerMapping: Map<string, string> }

    let defaults =
        { VolumePercent = 50
          RecentRoms = []
          Scale = 2
          ShowFullScreenInfo = true
          VideoFilter = Off
          BootRomSelection = Disabled
          RetroAchievementsEnabled = false
          RetroAchievementsHardcore = true
          RetroAchievementsUsername = ""
          KeyboardMapping = defaultKeyboardMapping
          ControllerMapping = defaultControllerMapping }

    // Manual JSON read/write: reflection-based JsonSerializer is disabled
    // under NativeAOT, and F# cannot use the C# source generator directly.
    let private parseSettingsFile (json: string) : SettingsFile =
        use document = JsonDocument.Parse json
        let root = document.RootElement

        if root.ValueKind <> JsonValueKind.Object then
            raise (InvalidDataException "Settings file is empty.")

        let tryGet (name: string) =
            match root.TryGetProperty name with
            | true, value -> Some value
            | _ -> None

        let getInt name =
            match tryGet name with
            | Some value when value.ValueKind = JsonValueKind.Number -> value.GetInt32()
            | _ -> 0

        let getBool name =
            match tryGet name with
            | Some value -> value.ValueKind = JsonValueKind.True
            | None -> false

        let getString name =
            match tryGet name with
            | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
            | _ -> null

        let getStringArray name =
            match tryGet name with
            | Some value when value.ValueKind = JsonValueKind.Array ->
                value.EnumerateArray()
                |> Seq.map (fun item ->
                    if item.ValueKind = JsonValueKind.String then
                        item.GetString()
                    else
                        null)
                |> Seq.toArray
            | _ -> null

        let getMapping name =
            match tryGet name with
            | Some value when value.ValueKind = JsonValueKind.Object ->
                let mapping = Dictionary<string, string>()

                for pair in value.EnumerateObject() do
                    if pair.Value.ValueKind = JsonValueKind.String then
                        mapping[pair.Name] <- pair.Value.GetString()

                mapping
            | _ -> null

        { Version = getInt "Version"
          VolumePercent = getInt "VolumePercent"
          RecentRoms = getStringArray "RecentRoms"
          Scale = getInt "Scale"
          ShowFullScreenInfo = getBool "ShowFullScreenInfo"
          VideoFilter = getString "VideoFilter"
          BootRomSelection = getString "BootRomSelection"
          RetroAchievementsEnabled = getBool "RetroAchievementsEnabled"
          RetroAchievementsHardcore = getBool "RetroAchievementsHardcore"
          RetroAchievementsUsername = getString "RetroAchievementsUsername"
          KeyboardMapping = getMapping "KeyboardMapping"
          ControllerMapping = getMapping "ControllerMapping" }

    let private serializeSettingsFile (file: SettingsFile) : string =
        use stream = new MemoryStream()
        use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
        writer.WriteStartObject()
        writer.WriteNumber("Version", file.Version)
        writer.WriteNumber("VolumePercent", file.VolumePercent)
        writer.WriteStartArray "RecentRoms"

        for rom in file.RecentRoms do
            writer.WriteStringValue rom

        writer.WriteEndArray()
        writer.WriteNumber("Scale", file.Scale)
        writer.WriteBoolean("ShowFullScreenInfo", file.ShowFullScreenInfo)
        writer.WriteString("VideoFilter", file.VideoFilter)
        writer.WriteString("BootRomSelection", file.BootRomSelection)
        writer.WriteBoolean("RetroAchievementsEnabled", file.RetroAchievementsEnabled)
        writer.WriteBoolean("RetroAchievementsHardcore", file.RetroAchievementsHardcore)
        writer.WriteString("RetroAchievementsUsername", file.RetroAchievementsUsername)

        let writeMapping (name: string) (mapping: Dictionary<string, string>) =
            writer.WriteStartObject name

            for pair in mapping do
                writer.WriteString(pair.Key, pair.Value)

            writer.WriteEndObject()

        writeMapping "KeyboardMapping" file.KeyboardMapping
        writeMapping "ControllerMapping" file.ControllerMapping
        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(stream.ToArray())

    let private protect action =
        try
            Ok(action ())
        with
        | :? IOException as ex -> Error ex.Message
        | :? InvalidDataException as ex -> Error ex.Message
        | :? UnauthorizedAccessException as ex -> Error ex.Message
        | :? System.Security.SecurityException as ex -> Error ex.Message
        | :? JsonException as ex -> Error ex.Message

    let private normalizePath path =
        if String.IsNullOrWhiteSpace path then
            None
        else
            Some(Path.GetFullPath path)

    let private normalizeKeyboardMapping (mapping: Map<string, string>) =
        let input =
            mapping
            |> Map.toSeq
            |> Seq.choose (fun (button, key) ->
                if String.IsNullOrWhiteSpace button || String.IsNullOrWhiteSpace key then
                    None
                else
                    Some(button.Trim(), key.Trim()))
            |> Seq.fold
                (fun (known: Map<string, string>) (button, key) ->
                    match
                        KeyboardButtonOrder
                        |> List.tryFind (fun knownButton ->
                            String.Equals(knownButton, button, StringComparison.OrdinalIgnoreCase))
                    with
                    | Some knownButton -> known.Add(knownButton, key)
                    | None -> known)
                Map.empty

        KeyboardButtonOrder
        |> List.fold
            (fun normalized button ->
                let defaultKey = defaultKeyboardMapping[button]
                let candidate = input |> Map.tryFind button |> Option.defaultValue defaultKey

                let keysAssignedToOtherButtons =
                    normalized
                    |> Map.toSeq
                    |> Seq.filter (fun (existingButton, _) -> existingButton <> button)
                    |> Seq.map snd
                    |> fun keys -> HashSet<string>(keys, StringComparer.OrdinalIgnoreCase)

                if keysAssignedToOtherButtons.Contains candidate then
                    normalized.Add(button, defaultKey)
                else
                    normalized.Add(button, candidate))
            defaultKeyboardMapping

    let private normalizeControllerMapping (mapping: Map<string, string>) =
        let validControls =
            HashSet<string>(ControllerControlNames, StringComparer.OrdinalIgnoreCase)

        let input =
            mapping
            |> Map.toSeq
            |> Seq.choose (fun (button, control) ->
                if String.IsNullOrWhiteSpace button || String.IsNullOrWhiteSpace control then
                    None
                else
                    Some(button.Trim(), control.Trim()))
            |> Seq.fold
                (fun (known: Map<string, string>) (button, control) ->
                    match
                        KeyboardButtonOrder
                        |> List.tryFind (fun knownButton ->
                            String.Equals(knownButton, button, StringComparison.OrdinalIgnoreCase))
                    with
                    | Some knownButton -> known.Add(knownButton, control)
                    | None -> known)
                Map.empty

        KeyboardButtonOrder
        |> List.fold
            (fun normalized button ->
                let defaultControl = defaultControllerMapping[button]
                let candidate = input |> Map.tryFind button |> Option.defaultValue defaultControl

                let controlsAssignedToOtherButtons =
                    normalized
                    |> Map.toSeq
                    |> Seq.filter (fun (existingButton, _) -> existingButton <> button)
                    |> Seq.map snd
                    |> fun controls -> HashSet<string>(controls, StringComparer.OrdinalIgnoreCase)

                if
                    validControls.Contains candidate
                    && not (controlsAssignedToOtherButtons.Contains candidate)
                then
                    normalized.Add(button, candidate)
                else
                    normalized.Add(button, defaultControl))
            defaultControllerMapping

    let normalize settings =
        let recent =
            settings.RecentRoms
            |> List.choose normalizePath
            |> List.distinctBy (fun path -> path.ToUpperInvariant())
            |> List.truncate MaxRecentRoms

        let scale =
            match settings.Scale with
            | 1
            | 2
            | 4
            | 8 -> settings.Scale
            | _ -> defaults.Scale

        { VolumePercent = Math.Clamp(settings.VolumePercent, 0, 100)
          RecentRoms = recent
          Scale = scale
          ShowFullScreenInfo = settings.ShowFullScreenInfo
          VideoFilter = settings.VideoFilter
          BootRomSelection = settings.BootRomSelection
          RetroAchievementsEnabled = settings.RetroAchievementsEnabled
          RetroAchievementsHardcore = settings.RetroAchievementsHardcore
          RetroAchievementsUsername =
            if String.IsNullOrWhiteSpace settings.RetroAchievementsUsername then
                ""
            else
                settings.RetroAchievementsUsername.Trim()
          KeyboardMapping = normalizeKeyboardMapping settings.KeyboardMapping
          ControllerMapping = normalizeControllerMapping settings.ControllerMapping }

    let private settingsPath (root: string) =
        if Path.HasExtension root then
            root
        else
            Path.Combine(root, "settings.json")

    let private appDirectory specialFolder =
        let root = Environment.GetFolderPath specialFolder

        if String.IsNullOrWhiteSpace root then
            Path.Combine(Path.GetTempPath(), "BubiBoy")
        else
            Path.Combine(root, "BubiBoy")

    let defaultPath () =
        match Environment.GetEnvironmentVariable("BUBIBOY_SETTINGS_PATH") with
        | path when not (String.IsNullOrWhiteSpace path) -> settingsPath path
        | _ ->
            let specialFolder =
                if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
                    Environment.SpecialFolder.LocalApplicationData
                else
                    Environment.SpecialFolder.ApplicationData

            appDirectory specialFolder |> settingsPath

    let legacyDefaultPath () =
        match Environment.GetEnvironmentVariable("BUBIBOY_SETTINGS_PATH") with
        | path when not (String.IsNullOrWhiteSpace path) -> None
        | _ when RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ->
            Environment.SpecialFolder.ApplicationData
            |> appDirectory
            |> settingsPath
            |> Some
        | _ -> None

    let loadFromPath path =
        if String.IsNullOrWhiteSpace path then
            Error "Settings path is empty."
        elif not (File.Exists path) then
            Ok defaults
        else
            protect (fun () ->
                let file =
                    parseSettingsFile (File.ReadAllText path)

                if isNull (box file) then
                    raise (InvalidDataException "Settings file is empty.")
                elif
                    file.Version <> CurrentVersion
                    && file.Version <> 8
                    && file.Version <> 7
                    && file.Version <> 6
                    && file.Version <> 5
                    && file.Version <> 4
                    && file.Version <> 3
                    && file.Version <> 2
                    && file.Version <> 1
                then
                    raise (InvalidDataException $"Unsupported settings version {file.Version}.")
                else
                    let keyboardMapping =
                        if file.Version < 3 || isNull file.KeyboardMapping then
                            defaultKeyboardMapping
                        else
                            file.KeyboardMapping |> Seq.map (fun pair -> pair.Key, pair.Value) |> Map.ofSeq

                    let controllerMapping =
                        if file.Version < 4 || isNull file.ControllerMapping then
                            defaultControllerMapping
                        else
                            file.ControllerMapping
                            |> Seq.map (fun pair -> pair.Key, pair.Value)
                            |> Map.ofSeq

                    let bootRomSelection =
                        if file.Version < 5 then
                            Disabled
                        else
                            match file.BootRomSelection with
                            | "Automatic" -> Automatic
                            | "Cgb" -> Cgb
                            | "Dmg" -> Dmg
                            | _ -> Disabled

                    let videoFilter =
                        if file.Version < 7 then
                            Off
                        else
                            match file.VideoFilter with
                            | "Smooth" -> Smooth
                            | "Lcd" -> Lcd
                            | _ -> Off

                    normalize
                        { VolumePercent = file.VolumePercent
                          RecentRoms =
                            if isNull file.RecentRoms then
                                []
                            else
                                Array.toList file.RecentRoms
                          Scale = if file.Version = 1 then defaults.Scale else file.Scale
                          ShowFullScreenInfo =
                            if file.Version < 6 then
                                defaults.ShowFullScreenInfo
                            else
                                file.ShowFullScreenInfo
                          VideoFilter = videoFilter
                          BootRomSelection = bootRomSelection
                          RetroAchievementsEnabled = file.Version >= 8 && file.RetroAchievementsEnabled
                          RetroAchievementsHardcore =
                            if file.Version >= 9 then
                                file.RetroAchievementsHardcore
                            else
                                true
                          RetroAchievementsUsername =
                            if file.Version < 8 || String.IsNullOrWhiteSpace file.RetroAchievementsUsername then
                                ""
                            else
                                file.RetroAchievementsUsername
                          KeyboardMapping = keyboardMapping
                          ControllerMapping = controllerMapping })

    let saveToPath path settings =
        if String.IsNullOrWhiteSpace path then
            Error "Settings path is empty."
        else
            let normalized = normalize settings

            let file =
                { Version = CurrentVersion
                  VolumePercent = normalized.VolumePercent
                  RecentRoms = List.toArray normalized.RecentRoms
                  Scale = normalized.Scale
                  ShowFullScreenInfo = normalized.ShowFullScreenInfo
                  VideoFilter =
                    match normalized.VideoFilter with
                    | Off -> "Off"
                    | Smooth -> "Smooth"
                    | Lcd -> "Lcd"
                  BootRomSelection =
                    match normalized.BootRomSelection with
                    | Disabled -> "Disabled"
                    | Automatic -> "Automatic"
                    | Cgb -> "Cgb"
                    | Dmg -> "Dmg"
                  RetroAchievementsEnabled = normalized.RetroAchievementsEnabled
                  RetroAchievementsHardcore = normalized.RetroAchievementsHardcore
                  RetroAchievementsUsername = normalized.RetroAchievementsUsername
                  KeyboardMapping = Dictionary<string, string>(normalized.KeyboardMapping)
                  ControllerMapping = Dictionary<string, string>(normalized.ControllerMapping) }

            protect (fun () ->
                let directory = Path.GetDirectoryName path

                if not (String.IsNullOrWhiteSpace directory) then
                    Directory.CreateDirectory directory |> ignore

                File.WriteAllText(path, serializeSettingsFile file))

    let rememberRom romPath settings =
        match normalizePath romPath with
        | None -> normalize settings
        | Some fullPath ->
            let existing =
                settings.RecentRoms
                |> List.choose normalizePath
                |> List.filter (fun path -> not (String.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase)))

            normalize
                { settings with
                    RecentRoms = fullPath :: existing }

    let withVolumePercent percent settings =
        normalize
            { settings with
                VolumePercent = percent }

    let withScale scale settings =
        normalize { settings with Scale = scale }

    let withShowFullScreenInfo enabled settings =
        normalize
            { settings with
                ShowFullScreenInfo = enabled }

    let withVideoFilter filter settings =
        normalize { settings with VideoFilter = filter }

    let withBootRomSelection selection settings =
        normalize
            { settings with
                BootRomSelection = selection }

    let withRetroAchievements enabled hardcore username settings =
        normalize
            { settings with
                RetroAchievementsEnabled = enabled
                RetroAchievementsHardcore = hardcore
                RetroAchievementsUsername = username }

    let withKeyboardMapping mapping settings =
        normalize
            { settings with
                KeyboardMapping = mapping }

    let withControllerMapping mapping settings =
        normalize
            { settings with
                ControllerMapping = mapping }
