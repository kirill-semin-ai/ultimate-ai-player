local mp = require('mp')
local utils = require('mp.utils')

-- The launcher reads the shipped policy and passes it unchanged with the
-- session settings. Lua's Windows CRT file APIs need not interpret any paths.
local config = assert(utils.parse_json(os.getenv('ULTIMATE_AI_SESSION_CONFIG')))
local evaluate = assert((loadstring or load)(config.policySource, '@sdr_guard.lua'))()
local property = 'user-data/ultimate-ai/profile'
local ai_failed_property = 'user-data/ultimate-ai/ai-failed'
local guard_fatal_property = 'user-data/ultimate-ai/guard-fatal'
local original = 'Original'
local requested = original
local cinema_filter = config.cinemaFilter
local adaptive_width, adaptive_height
local adaptive_failed = false
local active = original
local disabled = false
local started_file = false
local saved_options = nil
local installed_anime = nil

if config.animeSlot then
    for _, item in ipairs(mp.get_property_native('vf') or {}) do
        if item.name == 'animejanai' and item.label == 'aji' and item.enabled ~= false then
            installed_anime = item
            installed_anime.params = item.params or {}
            local prefix = '~~/../animejanai/'
            for key, value in pairs(installed_anime.params) do
                if value:sub(1, #prefix) == prefix then
                    installed_anime.params[key] = config.animeDirectory .. '/' .. value:sub(#prefix + 1)
                end
            end
            installed_anime.params.slot = tostring(config.animeSlot)
            installed_anime.params.stats = config.animeStats
            break
        end
    end
end

local function clear_filters()
    return mp.set_property('vf', '')
end

local function reset()
    if not clear_filters() then
        disabled = true
        mp.set_property_bool(guard_fatal_property, true)
        mp.commandv('stop')
        return false
    end
    if saved_options then
        for key, value in pairs(saved_options) do mp.set_property(key, value) end
        saved_options = nil
    end
    active = original
    mp.set_property(property, active)
    return true
end

local function disable_ai(retry_full)
    if retry_full and adaptive_width and not adaptive_failed then
        adaptive_failed = true
        mp.set_property_bool('user-data/ultimate-ai/adaptive-failed', true)
        cinema_filter, adaptive_width, adaptive_height = config.cinemaFilter, nil, nil
        reset()
        return
    end
    disabled = true
    mp.set_property_bool(ai_failed_property, true)
    reset()
end

local function same_filter(actual, expected)
    if not actual or actual.name ~= expected.name or actual.label ~= expected.label or actual.enabled == false then
        return false
    end
    for key, value in pairs(expected.params or {}) do
        if (actual.params or {})[key] ~= value then return false end
    end
    return true
end

local function target_filter()
    if disabled or not started_file or requested == original then return nil end
    local raw = mp.get_property_native('video-dec-params')
    local resolved = mp.get_property_native('video-params')
    local tracks = mp.get_property_native('track-list')
    local fps = mp.get_property_number('container-fps')
    local limits = requested == 'CinemaBalanced' and config.eligibility or nil
    if evaluate(raw, resolved, tracks, fps, limits, false) ~= 'eligible' then return nil end
    if requested == 'CinemaBalanced' then
        if adaptive_width and (raw.w ~= adaptive_width or raw.h ~= adaptive_height) then return nil end
        return cinema_filter
    end
    if requested == 'Anime' and raw and fps and fps > 0
        and math.max(raw.w, raw.h) < 3840 and math.min(raw.w, raw.h) < 1440
        and (raw.rotate or 0) == 0 and (resolved.rotate or 0) == 0 then
        return installed_anime
    end
    return nil
end

local function refresh()
    local expected = target_filter()
    local filters = mp.get_property_native('vf') or {}
    if not expected then
        if active ~= original or #filters ~= 0 then reset() end
        return
    end
    if active == requested and #filters == 1 and same_filter(filters[1], expected) then return end
    if active == requested or #filters ~= 0 then
        disable_ai(#filters == 0)
        return
    end
    if not reset() then return end
    if requested == 'CinemaBalanced' then
        saved_options = {}
        for key, value in pairs(config.cinemaOptions) do
            saved_options[key] = mp.get_property(key)
            if not mp.set_property(key, value) then
                disable_ai()
                return
            end
        end
    end
    if not mp.set_property_native('vf', { expected }) then
        disable_ai(true)
        return
    end
    active = requested
    mp.set_property(property, active)
end

mp.add_hook('on_load', 1, function()
    started_file = false
    requested = original
    reset()
end)
mp.register_event('file-loaded', function()
    started_file = true
    refresh()
end)
mp.register_event('end-file', function()
    started_file = false
    requested = original
    reset()
end)
for _, name in ipairs({'video-dec-params', 'video-params', 'track-list', 'container-fps', 'vf'}) do
    mp.observe_property(name, 'native', refresh)
end
mp.register_script_message('profile', function(value, variant, width, height)
    if value == 'CinemaBalanced' and config.cinemaFilter then
        local current = config.cinemaFilter
        local w, h
        if variant and variant ~= '0' and not adaptive_failed then
            if not variant:match('^[1-9]%d?$') or tonumber(variant) > 32 or
                type(current.params.conf) ~= 'string' then return end
            w, h = tonumber(width), tonumber(height)
            if not w or not h or w <= 0 or h <= 0 then return end
            local params = {}
            for k, v in pairs(current.params) do params[k] = v end
            -- Only numbered variants of this session's verified configuration.
            params.conf = params.conf .. '.' .. variant
            params.stats = params.stats .. '.' .. variant
            current = {name=current.name, label=current.label, enabled=true, params=params}
        end
        if active == value and cinema_filter.params.conf ~= current.params.conf then
            if not reset() then return end
        end
        cinema_filter, adaptive_width, adaptive_height = current, w, h
    end
    if value == original or (value == 'CinemaBalanced' and config.cinemaFilter)
        or (value == 'Anime' and installed_anime) then
        requested = value
        refresh()
    end
end)

mp.set_property_bool('user-data/ultimate-ai/adaptive-failed', false)
mp.set_property_bool(ai_failed_property, false)
mp.set_property_bool(guard_fatal_property, false)
if reset() then
    mp.set_property_bool('user-data/ultimate-ai/anime-available', installed_anime ~= nil)
    mp.set_property_bool('user-data/ultimate-ai/ready', true)
end
