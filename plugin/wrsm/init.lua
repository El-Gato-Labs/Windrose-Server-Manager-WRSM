local API = WindrosePlus.API

local PLUGIN_VERSION = "0.2.0"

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

-- Markers closer than 100 units to the origin on both axes are treated as unplaced.
local function marker_in_range(x, y)
    return x and (math.abs(tonumber(x) or 0) >= 100 or math.abs(tonumber(y) or 0) >= 100)
end

local function append_marker_line(lines, kind, name, x, y, z)
    if marker_in_range(x, y) then
        table.insert(lines, string.format("%s|%s|%.2f|%.2f|%.2f", kind, tostring(name), tonumber(x) or 0, tonumber(y) or 0, tonumber(z) or 0))
        return true
    end
    return false
end

-- Needle lists are lowercased once at load; classification lowercases each actor name once.
local function lower_list(needles)
    local lowered = {}
    for i, needle in ipairs(needles) do
        lowered[i] = string.lower(needle)
    end
    return lowered
end

local function contains_lowered(lowered_text, lowered_needles)
    for _, needle in ipairs(lowered_needles) do
        if lowered_text:find(needle, 1, true) then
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

local EXCLUDED_NEEDLES = lower_list({ "PlayerController", "PlayerState", "GameMode", "GameState", "HUD", "Camera", "Landscape" })
local CHARACTER_NEEDLES = lower_list({ "R5Character" })
local SHIP_NEEDLES = lower_list({ "Ship", "Boat", "Brig", "Ketch", "ShallowBoat" })
local FAST_TRAVEL_NEEDLES = lower_list({ "FastTravel", "TravelBell", "Bell" })
local BUILDING_NEEDLES = lower_list({ "Building", "Foundation", "Wall", "Door", "Crafting", "Station", "Chest", "Bed" })
local RESOURCE_NEEDLES = lower_list({ "Mineral", "Resource", "Ore", "Node", "Tree", "Plant", "Aloe", "Banana", "Coconut", "Corn", "Clay", "Sulfur", "Sulphur", "Palm", "Flax", "Lime", "Leek", "Herb", "Mushroom", "Bromelia", "Sugar", "Tomato", "Potato", "Salt", "Silver", "Copper", "Gold", "Iron", "Ancient", "Scrap", "Scallop", "Soil", "Fiber", "Cayenne", "Pepper" })
local PICKUP_NEEDLES = lower_list({ "Pickup", "Loot", "Item", "Drop" })
local MOB_NEEDLES = lower_list({ "Skeleton", "Ksant", "Employee", "Dodo", "Crab", "Crocodile", "Creature", "Animal", "NPC", "Mob", "MortarMan" })

local function classify_actor_marker(full_name)
    local text = tostring(full_name or "")
    if text == "" then
        return nil
    end

    local lowered = string.lower(text)
    if contains_lowered(lowered, EXCLUDED_NEEDLES) then
        return nil
    end

    if contains_lowered(lowered, CHARACTER_NEEDLES) then
        return nil
    end

    if contains_lowered(lowered, SHIP_NEEDLES) then
        return "ship"
    end

    if contains_lowered(lowered, FAST_TRAVEL_NEEDLES) then
        return "fast-travel"
    end

    if contains_lowered(lowered, BUILDING_NEEDLES) then
        return "building"
    end

    if contains_lowered(lowered, RESOURCE_NEEDLES) then
        return "resource"
    end

    if contains_lowered(lowered, PICKUP_NEEDLES) then
        return "pickup"
    end

    if contains_lowered(lowered, MOB_NEEDLES) then
        return "mob"
    end

    return nil
end

-- visited: optional set of full names already seen in this scan; an actor whose full name is in it
-- is skipped. Only the feed passes it, so wrsm.map keeps its position-key-only de-duplication.
local function read_actor_marker(actor, fallback_kind, visited)
    if not actor or not actor:IsValid() then
        return nil
    end

    local full_name = ""
    pcall(function()
        full_name = actor:GetFullName()
    end)
    if visited and full_name ~= "" then
        if visited[full_name] then
            return nil
        end
        visited[full_name] = true
    end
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
        z = z,
        full_name = full_name,
        -- Only the feed reads this (to keep player pawns out of its mob list); wrsm.map ignores it.
        is_character = kind == "mob" and string.lower(tostring(full_name)):find("r5character", 1, true) ~= nil
    }
end

-- pawns: optional pre-fetched FindAllOf("Pawn") result, so a caller that also scans pawns
-- for markers can share one scan.
local function collect_players(pawns)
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

    pawns = pawns or FindAllOf("Pawn")
    if pawns then
        for _, pawn in ipairs(pawns) do
            -- A single bad pawn is skipped instead of losing every player.
            pcall(function()
                if pawn:IsValid() then
                    local full_name = pawn:GetFullName()
                    if full_name:find("R5Character") then
                        local x, y, z = read_actor_location(pawn)
                        add_player(read_player_name(pawn, nil), x, y, z)
                    end
                end
            end)
        end
    end

    return players
end

local MARKER_KIND_ORDER = { "resource", "pickup", "fast-travel", "ship", "mob", "building", "poi" }
local MARKER_KIND_LIMITS = {
    ["resource"] = 900,
    ["pickup"] = 300,
    ["fast-travel"] = 150,
    ["ship"] = 100,
    ["mob"] = 300,
    ["building"] = 150,
    ["poi"] = 150
}
local MARKER_TOTAL_LIMIT = 1800
local MARKER_ACTOR_CLASSES = {
    { class = "R5MineralNode", fallback = "resource" },
    { class = "R5Pickup", fallback = "pickup" },
    { class = "Pawn", fallback = "mob" },
    { class = "Actor", fallback = nil }
}
local MOB_ACTOR_CLASSES = {
    { class = "Pawn", fallback = "mob" }
}

-- Scans the given actor classes into per-kind candidate buckets. prefetched maps a class name
-- to an already fetched FindAllOf result. dedupe_by_name skips an actor already seen under another
-- class in the same scan. Returns the buckets and how many actors were visited.
local function scan_marker_classes(classes, prefetched, dedupe_by_name)
    local buckets = {}
    for _, kind in ipairs(MARKER_KIND_ORDER) do
        buckets[kind] = {}
    end

    local candidate_seen = {}
    local visited = dedupe_by_name and {} or nil
    local actor_count = 0
    for _, actor_class in ipairs(classes) do
        local actors = prefetched and prefetched[actor_class.class] or FindAllOf(actor_class.class)
        if actors then
            for _, actor in ipairs(actors) do
                actor_count = actor_count + 1
                local read_ok, marker = pcall(read_actor_marker, actor, actor_class.fallback, visited)
                if read_ok and marker and buckets[marker.kind] and not candidate_seen[marker.key] then
                    candidate_seen[marker.key] = true
                    marker.source_class = actor_class.class
                    table.insert(buckets[marker.kind], marker)
                end
            end
        end
    end

    return buckets, actor_count
end

-- Applies the per-kind and total limits and returns the surviving markers in kind order.
-- only_kind optionally restricts the result to a single kind.
local function select_markers(buckets, only_kind)
    local selected = {}
    local seen = {}
    local emitted = 0
    for _, kind in ipairs(MARKER_KIND_ORDER) do
        if only_kind == nil or only_kind == kind then
            local bucket = buckets[kind] or {}
            local limit = MARKER_KIND_LIMITS[kind] or 100
            local kind_emitted = 0
            for _, marker in ipairs(bucket) do
                if emitted >= MARKER_TOTAL_LIMIT or kind_emitted >= limit then
                    break
                end
                if not seen[marker.key] and marker_in_range(marker.x, marker.y) then
                    seen[marker.key] = true
                    table.insert(selected, marker)
                    kind_emitted = kind_emitted + 1
                    emitted = emitted + 1
                end
            end
        end
    end
    return selected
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

-- Returns a list of landmasses: { name, kind = "landscape-component" | "landscape", x, y, width, height }.
local function collect_landmasses()
    local landmasses = {}
    local landscapes = FindAllOf("Landscape")
    if not landscapes then
        return landmasses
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
                    table.insert(landmasses, {
                        name = string.format(
                            "%s %d,%d",
                            tostring(land.name),
                            math.floor(tonumber(section_x) or 0),
                            math.floor(tonumber(section_y) or 0)),
                        kind = "landscape-component",
                        x = tonumber(x) or 0,
                        y = tonumber(y) or 0,
                        width = tonumber(width) or 0,
                        height = tonumber(height) or 0
                    })
                    emitted = emitted + 1
                    current_component_count = current_component_count + 1
                end
            end
        end
    end

    if emitted == 0 then
        for i, land in ipairs(landscape_entries) do
            local size = 765 * math.max(land.scale_x, land.scale_y)
            table.insert(landmasses, {
                name = tostring(land.name or ("Landscape " .. tostring(i))),
                kind = "landscape",
                x = (tonumber(land.x) or 0) + size / 2,
                y = (tonumber(land.y) or 0) + size / 2,
                width = size,
                height = size
            })
        end
    end

    return landmasses
end

local function collect_layout_lines()
    local lines = { ok("layout") }
    for _, land in ipairs(collect_landmasses()) do
        if land.kind == "landscape-component" then
            table.insert(lines, string.format(
                "cell|%s|%.2f|%.2f|%.2f|%.2f|0|landscape-component",
                land.name, land.x, land.y, land.width, land.height))
        else
            table.insert(lines, string.format(
                "land|%s|%.2f|%.2f|%.2f|%.2f|0|landscape",
                land.name, land.x, land.y, land.width, land.height))
        end
    end
    return lines
end

-- ---------------------------------------------------------------------------
-- Live-map / world-layout file feed
-- ---------------------------------------------------------------------------
-- The tick callback runs on the game thread when WindrosePlus can dispatch there. In WindrosePlus
-- direct-dispatch mode (no ExecuteInGameThread) it runs inline instead; that exposure is the same
-- as WindrosePlus's own writers and the RCON wrsm.map, so the feed stays enabled in that mode.

local FEED_TICK_MS = 2000
local FEED_ACTIVE_INTERVAL = 2      -- seconds between live-map writes while players are online
local FEED_IDLE_INTERVAL = 10       -- seconds between live-map writes while the server is idle
local FEED_MOB_IDLE_INTERVAL = 30   -- minimum seconds between mob scans while idle
local FEED_MARKER_INTERVAL = 60     -- minimum seconds between full marker scans
local FEED_MARKER_IDLE_INTERVAL = 300 -- minimum seconds between full marker scans while idle with no players
local FEED_LAYOUT_RETRY = 30        -- seconds between layout attempts until a landmass is found
local FEED_LAYOUT_REFRESH = 900     -- seconds between layout refreshes once found
local FEED_WRITE_ATTEMPTS = 3       -- immediate remove+rename attempts per write
local FEED_BACKOFF_FAILURES = 5     -- consecutive failed writes of one file before backing off
local FEED_WRITE_RETRY = 10         -- seconds to back off a file after repeated failed writes
local FEED_HEALTH_FACTOR = 3        -- feed is healthy while the last write is within this many intervals
local FEED_LOG_INTERVAL = 60        -- minimum seconds between log lines per error site

local FEED_LIVE_MAP_FILE = "wrsm_live_map.json"
local FEED_LAYOUT_FILE = "wrsm_world_layout.json"
-- Plugin-specific temp suffix so it never collides with the temp file the WRSM server uses.
local FEED_TMP_SUFFIX = ".wrsm-plugin.tmp"
local FEED_POI_KINDS = {
    ["resource"] = true,
    ["pickup"] = true,
    ["fast-travel"] = true,
    ["ship"] = true,
    ["building"] = true,
    ["poi"] = true
}

local feed = {
    enabled = false,
    last_write = nil,           -- time of the last successful live-map write
    last_interval = FEED_ACTIVE_INTERVAL,
    current_interval = FEED_ACTIVE_INTERVAL, -- interval chosen by the latest tick
    last_player_count = nil,    -- players found by the previous player scan
    files = {},                 -- per-file write state, keyed by file name
    static_json = "",           -- cached JSON fragment: non-ship points of interest from the last full scan
    ships_json = "",            -- cached JSON fragment: pawn-based ships from the last pawn scan
    pois_json = "",             -- static_json and ships_json joined
    mobs_json = "",             -- cached JSON fragment: mobs from the last pawn scan
    markers_ts = nil,           -- time of the last successful full marker scan
    markers_attempt_at = nil,   -- time of the last full marker scan attempt, successful or not
    mobs_ts = nil,
    layout_next = 0,
    last_log = {}
}

local function feed_file_state(file_name)
    local state = feed.files[file_name]
    if not state then
        state = { failures = 0, retry_at = 0, backed_off = false }
        feed.files[file_name] = state
    end
    return state
end

local function feed_log(site, message)
    local now = os.time()
    local last = feed.last_log[site]
    if last and now - last < FEED_LOG_INTERVAL then
        return
    end
    feed.last_log[site] = now
    pcall(API.log, "warn", "WRSM", message)
end

local function finite_number(value)
    local n = tonumber(value)
    if n == nil and value ~= nil then
        n = tonumber(tostring(value))
    end
    if n == nil or n ~= n or n == math.huge or n == -math.huge then
        return nil
    end
    return n
end

local function json_number(value)
    local n = finite_number(value)
    if n == nil then
        return nil
    end
    return string.format("%.2f", n)
end

local function json_escape_char(char)
    if char == '"' then
        return '\\"'
    elseif char == "\\" then
        return "\\\\"
    end
    return string.format("\\u%04x", string.byte(char))
end

local function json_string(value)
    local text = tostring(value == nil and "" or value)
    return '"' .. text:gsub('[%c"\\]', json_escape_char) .. '"'
end

-- Returns a JSON object string, or nil when any coordinate is missing or not finite.
local function json_point(name, kind, x, y, z)
    local jx = json_number(x)
    local jy = json_number(y)
    local jz = json_number(z)
    if not (jx and jy and jz) then
        return nil
    end

    local kind_part = ""
    if kind then
        kind_part = ',"kind":' .. json_string(kind)
    end
    return '{"name":' .. json_string(name) .. kind_part ..
        ',"x":' .. jx .. ',"y":' .. jy .. ',"z":' .. jz .. "}"
end

local function json_landmass(land)
    local jx = json_number(land.x)
    local jy = json_number(land.y)
    local jw = json_number(land.width)
    local jh = json_number(land.height)
    if not (jx and jy and jw and jh) then
        return nil
    end

    return '{"name":' .. json_string(land.name) .. ',"kind":' .. json_string(land.kind) ..
        ',"x":' .. jx .. ',"y":' .. jy .. ',"width":' .. jw .. ',"height":' .. jh .. ',"rotation":0}'
end

-- Encodes markers as a comma-joined list of JSON objects (no brackets). forced_kind overrides the
-- marker kind and skips the points-of-interest kind filter.
local function encode_points(markers, forced_kind)
    local entries = {}
    for _, marker in ipairs(markers) do
        local kind = forced_kind or marker.kind
        if forced_kind or FEED_POI_KINDS[kind] then
            local entry = json_point(marker.name, kind, marker.x, marker.y, marker.z)
            if entry then
                table.insert(entries, entry)
            end
        end
    end
    return table.concat(entries, ",")
end

local function join_fragments(first, second)
    if first == "" then
        return second
    end
    if second == "" then
        return first
    end
    return first .. "," .. second
end

local function refresh_pois_json()
    feed.pois_json = join_fragments(feed.static_json, feed.ships_json)
end

-- Writes content to a temp file next to path and moves it into place. A failed write or flush
-- never reaches the target: the temp file is deleted instead. The move retries remove+rename
-- immediately because readers (the WRSM server, virus scanners) can hold the target briefly.
local function write_file_atomic(path, content)
    local tmp_path = path .. FEED_TMP_SUFFIX
    local file, open_err = io.open(tmp_path, "wb")
    if not file then
        return false, "open failed: " .. tostring(open_err)
    end

    local write_ok, write_err = file:write(content)
    local close_ok, close_err = file:close()
    if not write_ok then
        os.remove(tmp_path)
        return false, "write failed: " .. tostring(write_err)
    end
    if not close_ok then
        os.remove(tmp_path)
        return false, "close failed: " .. tostring(close_err)
    end

    local move_err = nil
    for _ = 1, FEED_WRITE_ATTEMPTS do
        local rename_ok, rename_err = os.rename(tmp_path, path)
        if rename_ok then
            return true
        end
        os.remove(path)
        rename_ok, rename_err = os.rename(tmp_path, path)
        if rename_ok then
            return true
        end
        move_err = rename_err
    end

    os.remove(tmp_path)
    return false, "rename failed: " .. tostring(move_err)
end

-- Writes one feed file and tracks its health separately from the other file. A failed write is
-- simply retried on the next tick; only FEED_BACKOFF_FAILURES consecutive failures back that file
-- off for FEED_WRITE_RETRY seconds, with one log line until it recovers.
local function feed_write(dir, file_name, content, now)
    local state = feed_file_state(file_name)
    local path = dir .. file_name
    local write_ok, err = write_file_atomic(path, content)
    if write_ok then
        if state.backed_off then
            state.backed_off = false
            pcall(API.log, "info", "WRSM", "WRSM live-map feed can write " .. path .. " again")
        end
        state.failures = 0
        state.retry_at = 0
        return true
    end

    state.failures = state.failures + 1
    if state.failures >= FEED_BACKOFF_FAILURES then
        state.retry_at = now + FEED_WRITE_RETRY
        if not state.backed_off then
            state.backed_off = true
            pcall(API.log, "warn", "WRSM", "WRSM live-map feed cannot write " .. path .. " (" .. tostring(err) ..
                "); retrying every " .. tostring(FEED_WRITE_RETRY) .. " seconds")
        end
    end
    return false
end

-- True when the live-map file was written successfully within FEED_HEALTH_FACTOR intervals.
local function feed_is_healthy()
    if not feed.enabled or not feed.last_write then
        return false
    end
    return os.time() - feed.last_write <= FEED_HEALTH_FACTOR * math.max(feed.last_interval, feed.current_interval)
end

-- Directory (with trailing backslash) that holds the WindrosePlus data files, or nil when the
-- game directory is unknown.
local function feed_data_dir()
    local game_dir = WindrosePlus._gameDir
    if type(game_dir) ~= "string" or game_dir == "" then
        return nil
    end
    local last = game_dir:sub(-1)
    if last ~= "\\" and last ~= "/" then
        game_dir = game_dir .. "\\"
    end
    return game_dir .. "windrose_plus_data\\"
end

local function feed_is_idle()
    if type(API.isIdle) ~= "function" then
        return false
    end
    local idle_ok, value = pcall(API.isIdle)
    return idle_ok and value == true
end

local function feed_update_layout(dir, now)
    local collect_ok, landmasses = pcall(collect_landmasses)
    if not collect_ok then
        feed.layout_next = now + FEED_LAYOUT_RETRY
        feed_log("layout", "WRSM layout scan failed: " .. tostring(landmasses))
        return
    end

    local entries = {}
    for _, land in ipairs(landmasses) do
        local entry = json_landmass(land)
        if entry then
            table.insert(entries, entry)
        end
    end
    if #entries == 0 then
        feed.layout_next = now + FEED_LAYOUT_RETRY
        return
    end

    local content = '{"source":"wrsm-plugin","generatedAt":' ..
        json_string(os.date("!%Y-%m-%dT%H:%M:%SZ", now)) ..
        ',"landmasses":[' .. table.concat(entries, ",") .. "]}"
    local wrote = feed_write(dir, FEED_LAYOUT_FILE, content, now)
    if wrote then
        feed.layout_next = now + FEED_LAYOUT_REFRESH
    else
        feed.layout_next = now + FEED_LAYOUT_RETRY
    end
end

-- Runs the full marker scan and returns the new JSON fragments, or nil when the world has no
-- actors yet.
local function run_marker_scan(pawns)
    local buckets, actor_count = scan_marker_classes(MARKER_ACTOR_CLASSES, { Pawn = pawns }, true)
    if actor_count == 0 then
        return nil
    end

    local static_markers = {}
    local pawn_ships = {}
    local mobs = {}
    for _, marker in ipairs(select_markers(buckets)) do
        if marker.kind == "mob" then
            -- Only pawn mobs, so the list matches what the pawn-only scans produce.
            if marker.source_class == "Pawn" and not marker.is_character then
                table.insert(mobs, marker)
            end
        elseif marker.kind == "ship" and marker.source_class == "Pawn" then
            -- Pawn-based ships are refreshed by every pawn scan, so they are cached separately.
            table.insert(pawn_ships, marker)
        else
            table.insert(static_markers, marker)
        end
    end

    return {
        static_json = encode_points(static_markers, nil),
        ships_json = encode_points(pawn_ships, nil),
        mobs_json = encode_points(mobs, "mob")
    }
end

-- Runs the pawn-only scan and returns fresh mob and ship JSON fragments.
local function run_mob_scan(pawns)
    local buckets = scan_marker_classes(MOB_ACTOR_CLASSES, { Pawn = pawns }, true)
    local mobs = {}
    for _, marker in ipairs(select_markers(buckets, "mob")) do
        if not marker.is_character then
            table.insert(mobs, marker)
        end
    end

    return {
        ships_json = encode_points(select_markers(buckets, "ship"), nil),
        mobs_json = encode_points(mobs, "mob")
    }
end

local function feed_scan_markers(pawns, now)
    -- markers_attempt_at gates the scan even when it fails, so a broken scan is not retried every tick.
    feed.markers_attempt_at = now
    local scan_ok, result = pcall(run_marker_scan, pawns)
    if not scan_ok then
        feed_log("markers", "WRSM marker scan failed: " .. tostring(result))
        return
    end
    if result == nil then
        -- The world has no actors yet; scan again on the next write tick.
        feed.markers_attempt_at = nil
        return
    end

    feed.static_json = result.static_json
    feed.ships_json = result.ships_json
    feed.mobs_json = result.mobs_json
    refresh_pois_json()
    feed.markers_ts = now
    feed.mobs_ts = now
end

local function feed_scan_mobs(pawns, now)
    local scan_ok, result = pcall(run_mob_scan, pawns)
    if not scan_ok then
        feed_log("mobs", "WRSM mob scan failed: " .. tostring(result))
        return
    end

    feed.ships_json = result.ships_json
    feed.mobs_json = result.mobs_json
    refresh_pois_json()
    feed.mobs_ts = now
end

local function feed_build_live_map(players, now, interval)
    local player_entries = {}
    for _, player in ipairs(players) do
        if marker_in_range(player.x, player.y) then
            local entry = json_point(player.name, nil, player.x, player.y, player.z)
            if entry then
                table.insert(player_entries, entry)
            end
        end
    end

    local markers_timestamp = "null"
    if feed.markers_ts then
        markers_timestamp = string.format("%d", math.floor(feed.markers_ts))
    end

    return '{"source":"wrsm-plugin","pluginVersion":' .. json_string(PLUGIN_VERSION) ..
        ',"schema":1,"timestamp":' .. string.format("%d", math.floor(now)) ..
        ',"intervalSeconds":' .. string.format("%d", interval) ..
        ',"markersTimestamp":' .. markers_timestamp ..
        ',"players":[' .. table.concat(player_entries, ",") ..
        '],"mobs":[' .. feed.mobs_json ..
        '],"pointsOfInterest":[' .. feed.pois_json .. "]}"
end

local function feed_tick()
    local dir = feed_data_dir()
    if not dir then
        return
    end

    local now = os.time()
    local live_state = feed_file_state(FEED_LIVE_MAP_FILE)
    local layout_state = feed_file_state(FEED_LAYOUT_FILE)

    if now >= feed.layout_next and now >= layout_state.retry_at then
        local layout_ok, layout_err = pcall(feed_update_layout, dir, now)
        if not layout_ok then
            feed.layout_next = now + FEED_LAYOUT_RETRY
            feed_log("layout", "WRSM layout update failed: " .. tostring(layout_err))
        end
    end

    if now < live_state.retry_at then
        return
    end

    -- Treat the server as active while the previous scan saw players, even if WindrosePlus still says idle.
    local idle = feed_is_idle() and not (feed.last_player_count and feed.last_player_count >= 1)
    local interval = idle and FEED_IDLE_INTERVAL or FEED_ACTIVE_INTERVAL
    feed.current_interval = interval
    -- Tick timing is whole-second and can jitter by a second, so allow one second of slack.
    if feed.last_write and now - feed.last_write < interval - 1 then
        return
    end

    local pawns = FindAllOf("Pawn") or {}

    -- If players cannot be collected, skip the write: an empty list would be read as "nobody online".
    local players_ok, players = pcall(collect_players, pawns)
    if not players_ok then
        feed_log("players", "WRSM player scan failed: " .. tostring(players))
        return
    end
    feed.last_player_count = #players

    local marker_interval = FEED_MARKER_INTERVAL
    if idle and #players == 0 then
        marker_interval = FEED_MARKER_IDLE_INTERVAL
    end
    if feed.markers_attempt_at == nil or now - feed.markers_attempt_at >= marker_interval then
        feed_scan_markers(pawns, now)
    elseif (not idle) or feed.mobs_ts == nil or now - feed.mobs_ts >= FEED_MOB_IDLE_INTERVAL then
        feed_scan_mobs(pawns, now)
    end

    local build_ok, content = pcall(feed_build_live_map, players, now, interval)
    if not build_ok then
        feed_log("build", "WRSM live-map build failed: " .. tostring(content))
        return
    end

    if feed_write(dir, FEED_LIVE_MAP_FILE, content, now) then
        feed.last_write = now
        feed.last_interval = interval
    end
end

local function start_feed()
    if type(API.registerTickCallback) ~= "function" then
        API.log("warn", "WRSM", "WindrosePlus " .. tostring(API.VERSION) ..
            " has no registerTickCallback; the WRSM live-map feed is unavailable and WRSM will fall back to RCON")
        return false
    end

    local generation = (tonumber(WindrosePlus._wrsmFeedGeneration) or 0) + 1
    WindrosePlus._wrsmFeedGeneration = generation

    local registered, register_err = pcall(API.registerTickCallback, function()
        if WindrosePlus._wrsmFeedGeneration ~= generation then
            return
        end
        local tick_ok, tick_err = pcall(feed_tick)
        if not tick_ok then
            feed_log("tick", "WRSM live-map feed tick failed: " .. tostring(tick_err))
        end
    end, FEED_TICK_MS)
    if not registered then
        API.log("warn", "WRSM", "WRSM live-map feed could not register its tick callback: " .. tostring(register_err))
        return false
    end

    return true
end

-- ---------------------------------------------------------------------------
-- Commands
-- ---------------------------------------------------------------------------

API.registerCommand("wrsm.version", function()
    return ok("version " .. PLUGIN_VERSION)
end, "Show WRSM plugin version", "wrsm.version")

API.registerCommand("wrsm.health", function()
    local players = collect_players()
    local feed_state = feed_is_healthy() and "on" or "off"
    return ok("healthy; players=" .. tostring(#players) .. "; windrosePlus=" .. tostring(API.VERSION) ..
        "; feed=" .. feed_state)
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

    local players = collect_players()
    for _, player in ipairs(players) do
        append_marker_line(lines, "player", player.name, player.x, player.y, player.z)
    end

    local buckets = scan_marker_classes(MARKER_ACTOR_CLASSES, nil)
    for _, marker in ipairs(select_markers(buckets)) do
        append_marker_line(lines, marker.kind, marker.name, marker.x, marker.y, marker.z)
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

feed.enabled = start_feed()

API.log("info", "WRSM", "WRSM plugin loaded (feed=" .. (feed.enabled and "on" or "off") .. ")")
