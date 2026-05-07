local API = WindrosePlus.API

local function ok(message)
    return "[WRSM] " .. message
end

local function join_args(args, start_index)
    local parts = {}
    for i = start_index, #args do
        table.insert(parts, tostring(args[i]))
    end
    return table.concat(parts, " ")
end

local function read_actor_location(actor)
    local x, y, z = nil, nil, nil
    local function set_location(loc)
        if loc and loc.X and loc.Y and loc.Z then
            x = loc.X
            y = loc.Y
            z = loc.Z
            return true
        end
        return false
    end

    pcall(function()
        set_location(actor:K2_GetActorLocation())
    end)
    if not x then
        pcall(function()
            local root = actor.RootComponent
            if root and root:IsValid() then
                set_location(root:K2_GetComponentLocation())
            end
        end)
    end
    if not x then
        pcall(function()
            local move = actor.ReplicatedMovement
            if move then
                set_location(move.Location)
            end
        end)
    end
    if not x then
        pcall(function()
            local root = actor.RootComponent
            if root and root:IsValid() then
                set_location(root.RelativeLocation)
            end
        end)
    end

    return x, y, z
end

local function read_player_name(actor, fallback)
    local name = nil
    local function coerce_name(value)
        if not value then
            return nil
        end

        local text = nil
        pcall(function()
            if value.ToString then
                text = tostring(value:ToString())
            end
        end)
        if not text then
            pcall(function()
                if value.GetString then
                    text = tostring(value:GetString())
                end
            end)
        end
        if not text then
            text = tostring(value)
        end
        if text == "" or text:find("^FString:") or text:find("^UScriptStruct:") then
            return nil
        end
        return text
    end

    pcall(function()
        if actor.PlayerState then
            if actor.PlayerState.PlayerNamePrivate then
                name = coerce_name(actor.PlayerState.PlayerNamePrivate)
            elseif actor.PlayerState.PlayerName then
                name = coerce_name(actor.PlayerState.PlayerName)
            elseif actor.PlayerState.GetPlayerName then
                name = coerce_name(actor.PlayerState:GetPlayerName())
            end
        end
    end)
    if not name then
        pcall(function()
            if actor.Controller and actor.Controller.PlayerState then
                local player_state = actor.Controller.PlayerState
                if player_state.PlayerNamePrivate then
                    name = coerce_name(player_state.PlayerNamePrivate)
                elseif player_state.PlayerName then
                    name = coerce_name(player_state.PlayerName)
                elseif player_state.GetPlayerName then
                    name = coerce_name(player_state:GetPlayerName())
                end
            end
        end)
    end
    if (not name or name == "") and fallback and not fallback:find("^FString:") then
        name = fallback
    end
    return name
end

local function append_marker_line(lines, kind, name, x, y, z)
    if x and (math.abs(tonumber(x) or 0) >= 100 or math.abs(tonumber(y) or 0) >= 100) then
        table.insert(lines, string.format("%s|%s|%.2f|%.2f|%.2f", kind, tostring(name), tonumber(x) or 0, tonumber(y) or 0, tonumber(z) or 0))
        return true
    end
    return false
end

local function append_actor_line(lines, kind, name, actor)
    local x, y, z = read_actor_location(actor)
    return append_marker_line(lines, kind, name, x, y, z)
end

local function contains_any(value, needles)
    local text = string.lower(tostring(value or ""))
    for _, needle in ipairs(needles) do
        if text:find(string.lower(needle), 1, true) then
            return true
        end
    end
    return false
end

local function clean_actor_name(full_name, fallback)
    local name = tostring(full_name or fallback or "Actor")
    name = name:match("BP_[%w]+_([^%s%.:/]+)") or
        name:match("BP_([^%s%.:/]+)") or
        name:match("([%w_]+)_C[%s%.:]") or
        name:match("([%w_]+)$") or
        name
    name = name:gsub("_C$", ""):gsub("_%d+$", "")
    if name == "" then
        return tostring(fallback or "Actor")
    end
    return name
end

local function normalize_actor_marker_name(kind, name)
    local text = tostring(name or "")
    local compact = string.lower(text:gsub("[%s_-]+", ""))
    if (kind == "fast-travel" or kind == "ship") and compact == "c" then
        return nil
    end

    if kind == "fast-travel" then
        if compact == "02" or compact == "fasttravelbell" then
            return "Fast Travel Bell"
        end

        if compact == "03" or compact == "factiontown" then
            return "Faction Town"
        end
    end

    return text
end

local function classify_actor_marker(full_name)
    local text = tostring(full_name or "")
    if text == "" or
        contains_any(text, { "PlayerController", "PlayerState", "GameMode", "GameState", "HUD", "Camera", "Landscape" }) then
        return nil
    end

    if contains_any(text, { "R5Character" }) then
        return nil
    end

    if contains_any(text, { "Ship", "Boat", "Brig", "Ketch", "ShallowBoat" }) then
        return "ship"
    end

    if contains_any(text, { "FastTravel", "TravelBell", "Bell" }) then
        return "fast-travel"
    end

    if contains_any(text, { "Building", "Foundation", "Wall", "Door", "Crafting", "Station", "Chest", "Bed" }) then
        return "building"
    end

    if contains_any(text, { "Mineral", "Resource", "Ore", "Node", "Tree", "Plant", "Aloe", "Banana", "Coconut", "Corn", "Clay", "Sulfur", "Sulphur", "Palm", "Flax", "Lime", "Leek", "Herb", "Mushroom", "Bromelia", "Sugar", "Tomato", "Potato", "Salt", "Silver", "Copper", "Gold", "Iron", "Ancient", "Scrap", "Scallop", "Soil", "Fiber", "Cayenne", "Pepper" }) then
        return "resource"
    end

    if contains_any(text, { "Pickup", "Loot", "Item", "Drop" }) then
        return "pickup"
    end

    if contains_any(text, { "Skeleton", "Ksant", "Employee", "Dodo", "Crab", "Crocodile", "Creature", "Animal", "NPC", "Mob", "MortarMan" }) then
        return "mob"
    end

    return nil
end

local function read_actor_marker(actor, fallback_kind)
    if not actor or not actor:IsValid() then
        return nil
    end

    local full_name = ""
    pcall(function()
        full_name = actor:GetFullName()
    end)
    local kind = classify_actor_marker(full_name) or fallback_kind
    if not kind then
        return nil
    end

    local x, y, z = read_actor_location(actor)
    if not x then
        return nil
    end

    local name = clean_actor_name(full_name, kind)
    name = normalize_actor_marker_name(kind, name)
    if not name or name == "" then
        return nil
    end

    local key = kind .. "|" .. tostring(name) .. "|" ..
        tostring(math.floor((tonumber(x) or 0) / 100)) .. "|" ..
        tostring(math.floor((tonumber(y) or 0) / 100))
    return {
        key = key,
        kind = kind,
        name = name,
        x = x,
        y = y,
        z = z
    }
end

local function append_unique_actor_marker(lines, seen, actor, fallback_kind)
    local marker = read_actor_marker(actor, fallback_kind)
    if not marker then
        return false
    end

    local key = marker.key
    if seen[key] then
        return false
    end

    seen[key] = true
    return append_marker_line(lines, marker.kind, marker.name, marker.x, marker.y, marker.z)
end

local function collect_players()
    local players = {}
    local seen = {}
    local function add_player(name, x, y, z)
        if not name or name == "" or not x then
            return
        end

        local key = tostring(math.floor((tonumber(x) or 0) / 100)) .. "|" .. tostring(math.floor((tonumber(y) or 0) / 100))
        if seen[key] then
            return
        end

        seen[key] = true
        table.insert(players, {
            name = tostring(name),
            x = tonumber(x) or 0,
            y = tonumber(y) or 0,
            z = tonumber(z) or 0
        })
    end

    local api_players = API.getPlayers() or {}
    for _, player in ipairs(api_players) do
        add_player(player.name, player.x, player.y, player.z)
    end

    local pawns = FindAllOf("Pawn")
    if pawns then
        for _, pawn in ipairs(pawns) do
            if pawn:IsValid() then
                local full_name = pawn:GetFullName()
                if full_name:find("R5Character") then
                    local x, y, z = read_actor_location(pawn)
                    add_player(read_player_name(pawn, nil), x, y, z)
                end
            end
        end
    end

    return players
end

local function read_number(value)
    if value == nil then
        return nil
    end

    if type(value) == "number" then
        return value
    end

    local text = tostring(value)
    local parsed = tonumber(text)
    if parsed then
        return parsed
    end

    return nil
end

local function read_object_number(object, property)
    local result = nil
    pcall(function()
        result = read_number(object[property])
    end)
    return result
end

local function read_component_scale(actor)
    local scale_x, scale_y = 100, 100
    pcall(function()
        local root = actor.RootComponent
        if root and root:IsValid() and root.RelativeScale3D then
            scale_x = read_number(root.RelativeScale3D.X) or scale_x
            scale_y = read_number(root.RelativeScale3D.Y) or scale_y
        end
    end)
    return scale_x, scale_y
end

local function collect_layout_lines()
    local lines = { ok("layout") }
    local landscapes = FindAllOf("Landscape")
    if not landscapes then
        return lines
    end

    local landscape_entries = {}
    for i, land in ipairs(landscapes) do
        if land:IsValid() then
            local x, y = read_actor_location(land)
            local scale_x, scale_y = read_component_scale(land)
            if x and y then
                local name = "Landscape " .. tostring(i)
                pcall(function()
                    local full_name = land:GetFullName()
                    name = full_name:match("Landscape_[%d]+") or name
                end)
                table.insert(landscape_entries, {
                    name = name,
                    x = tonumber(x) or 0,
                    y = tonumber(y) or 0,
                    scale_x = scale_x,
                    scale_y = scale_y
                })
            end
        end
    end

    local emitted = 0
    local components = FindAllOf("LandscapeComponent")
    if components and #landscape_entries > 0 then
        local landscape_index = 1
        local current_component_count = 0
        for _, component in ipairs(components) do
            if component:IsValid() then
                local section_x = read_object_number(component, "SectionBaseX") or 0
                local section_y = read_object_number(component, "SectionBaseY") or 0
                if current_component_count > 0 and section_x == 0 and section_y == 0 and landscape_index < #landscape_entries then
                    landscape_index = landscape_index + 1
                    current_component_count = 0
                end

                local land = landscape_entries[landscape_index]
                if land then
                    local size = read_object_number(component, "ComponentSizeQuads") or
                        read_object_number(component, "CollisionSizeQuads") or
                        255
                    local width = size * land.scale_x
                    local height = size * land.scale_y
                    local x = land.x + (section_x * land.scale_x) + width / 2
                    local y = land.y + (section_y * land.scale_y) + height / 2
                    table.insert(lines, string.format(
                        "cell|%s %d,%d|%.2f|%.2f|%.2f|%.2f|0|landscape-component",
                        tostring(land.name),
                        tonumber(section_x) or 0,
                        tonumber(section_y) or 0,
                        tonumber(x) or 0,
                        tonumber(y) or 0,
                        tonumber(width) or 0,
                        tonumber(height) or 0))
                    emitted = emitted + 1
                    current_component_count = current_component_count + 1
                end
            end
        end
    end

    if emitted == 0 then
        for i, land in ipairs(landscape_entries) do
            local size = 765 * math.max(land.scale_x, land.scale_y)
            table.insert(lines, string.format(
                "land|%s|%.2f|%.2f|%.2f|%.2f|0|landscape",
                tostring(land.name or ("Landscape " .. tostring(i))),
                (tonumber(land.x) or 0) + size / 2,
                (tonumber(land.y) or 0) + size / 2,
                size,
                size))
        end
    end

    return lines
end

API.registerCommand("wrsm.version", function()
    return ok("version 0.1.0")
end, "Show WRSM plugin version", "wrsm.version")

API.registerCommand("wrsm.health", function()
    local players = collect_players()
    return ok("healthy; players=" .. tostring(#players) .. "; windrosePlus=" .. tostring(API.VERSION))
end, "Show WRSM plugin health", "wrsm.health")

API.registerCommand("wrsm.players", function()
    local players = collect_players()
    if #players == 0 then
        return ok("no players online")
    end

    local lines = { ok("players:") }
    for _, player in ipairs(players) do
        table.insert(lines, string.format("%s @ %.0f, %.0f, %.0f", tostring(player.name), tonumber(player.x) or 0, tonumber(player.y) or 0, tonumber(player.z) or 0))
    end
    return table.concat(lines, "\n")
end, "List players through WRSM", "wrsm.players")

API.registerCommand("wrsm.map", function()
    local lines = { ok("map") }
    local seen = {}
    local candidate_seen = {}
    local emitted = 0
    local total_limit = 1800
    local kind_order = { "resource", "pickup", "fast-travel", "ship", "mob", "building", "poi" }
    local kind_limits = {
        ["resource"] = 900,
        ["pickup"] = 300,
        ["fast-travel"] = 150,
        ["ship"] = 100,
        ["mob"] = 300,
        ["building"] = 150,
        ["poi"] = 150
    }
    local buckets = {}
    for _, kind in ipairs(kind_order) do
        buckets[kind] = {}
    end

    local players = collect_players()
    for _, player in ipairs(players) do
        append_marker_line(lines, "player", player.name, player.x, player.y, player.z)
    end

    local actor_classes = {
        { class = "R5MineralNode", fallback = "resource" },
        { class = "R5Pickup", fallback = "pickup" },
        { class = "Pawn", fallback = "mob" },
        { class = "Actor", fallback = nil }
    }
    for _, actor_class in ipairs(actor_classes) do
        local actors = FindAllOf(actor_class.class)
        if actors then
            for _, actor in ipairs(actors) do
                local marker = read_actor_marker(actor, actor_class.fallback)
                if marker and buckets[marker.kind] and not candidate_seen[marker.key] then
                    candidate_seen[marker.key] = true
                    table.insert(buckets[marker.kind], marker)
                end
            end
        end
    end

    for _, kind in ipairs(kind_order) do
        local bucket = buckets[kind] or {}
        local limit = kind_limits[kind] or 100
        local kind_emitted = 0
        for _, marker in ipairs(bucket) do
            if emitted >= total_limit or kind_emitted >= limit then
                break
            end
            if not seen[marker.key] and append_marker_line(lines, marker.kind, marker.name, marker.x, marker.y, marker.z) then
                seen[marker.key] = true
                kind_emitted = kind_emitted + 1
                emitted = emitted + 1
            end
        end
    end

    return table.concat(lines, "\n")
end, "List live WRSM map markers", "wrsm.map")

API.registerCommand("wrsm.layout", function()
    return table.concat(collect_layout_lines(), "\n")
end, "Export WRSM world layout", "wrsm.layout")

API.registerCommand("wrsm.announce", function(args)
    local message = join_args(args, 1)
    if message == "" then
        return ok("usage: wrsm.announce <message>")
    end

    API.log("info", "WRSM", message)
    return ok("announcement logged")
end, "Write a WRSM announcement to the server log", "wrsm.announce <message>")

API.registerCommand("wrsm.safe_action", function(args)
    local action = tostring(args[1] or "")
    if action == "" then
        return ok("usage: wrsm.safe_action <action> [target]")
    end

    return ok("unsupported action: " .. action)
end, "WRSM safe action capability endpoint", "wrsm.safe_action <action> [target]")

API.log("info", "WRSM", "WRSM plugin loaded")
