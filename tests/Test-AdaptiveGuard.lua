-- Unit-test the session script's filter lifecycle. CUDA inference is covered by the hardware benchmark.
local runtime = rawget(_G, 'mp')

local function verify(base_fails)
    local events, messages, properties, attempts = {}, {}, {}, {}
    local blocked = true
    local source = {w = 1920, h = 1080}
    local control = {
        get_property_native = function(key)
            if key == 'video-dec-params' or key == 'video-params' then return source end
            return properties[key]
        end,
        get_property_number = function() return 24 end,
        get_property = function(key) return properties[key] end,
        set_property_bool = function(key, value) properties[key] = value end,
        set_property = function(key, value)
            properties[key] = key == 'vf' and {} or value
            return true
        end,
        set_property_native = function(key, value)
            local conf = value[1].params.conf
            attempts[#attempts + 1] = conf
            if (conf == 'base.1' and blocked) or (conf == 'base' and base_fails) then return false end
            properties[key] = value
            return true
        end,
        add_hook = function() end,
        register_event = function(name, fn) events[name] = fn end,
        observe_property = function() end,
        register_script_message = function(name, fn) messages[name] = fn end
    }
    package.loaded.mp = control
    package.loaded['mp.utils'] = {parse_json = function()
        return {
            policySource = "return function() return 'eligible' end",
            cinemaOptions = {},
            cinemaFilter = {name = 'animejanai', label = 'cinema', params = {conf = 'base', stats = 'log'}}
        }
    end}
    dofile('launcher/Data/ultimate_ai_session.lua')
    events['file-loaded']()
    messages.profile('CinemaBalanced', '1', '1920', '1080')
    assert(properties['user-data/ultimate-ai/adaptive-failed'] and not properties['user-data/ultimate-ai/ai-failed'])
    assert(#attempts == 1 and attempts[1] == 'base.1')
    messages.profile('CinemaBalanced', '0', '0', '0')
    assert(#attempts == 2 and attempts[2] == 'base')
    assert(properties['user-data/ultimate-ai/ai-failed'] == base_fails)
    assert(properties['user-data/ultimate-ai/profile'] == (base_fails and 'Original' or 'CinemaBalanced'))
    blocked = false
    messages.profile('CinemaBalanced', '1', '1920', '1080')
    assert(#attempts == 2, 'An adaptive failure must disable the variant for this session')
end

local ok, err = pcall(function() verify(false); verify(true) end)
if ok then print('PASS failed adaptive slot falls back to the canonical chain once, then Original on canonical failure.')
else print(tostring(err)) end
if runtime then runtime.commandv('quit', ok and 0 or 1) else assert(ok, err) end
