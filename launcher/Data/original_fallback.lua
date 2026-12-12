local mp = require('mp')
local utils = require('mp.utils')
local msg = require('mp.msg')

local config = assert(utils.parse_json(os.getenv('ULTIMATE_AI_FALLBACK')))
local loaded = false
local last_write = -10

-- The launcher reads fixed statuses and numbers from its redirected streams.
local function status(value)
    msg.info('UAI_ORIGINAL_STATUS ' .. value)
end

local function metrics()
    if not loaded then return end
    local now = mp.get_time()
    if now - last_write < 0.25 then return end
    last_write = now
    local video = mp.get_property_native('video-out-params') or {}
    status(string.format('loaded %d %d %.3f %.3f', video.w or 0, video.h or 0,
        mp.get_property_number('estimated-vf-fps', 0), mp.get_property_number('time-pos', 0)))
end

mp.register_event('file-loaded', function()
    loaded = true
    metrics()
end)
mp.observe_property('time-pos', 'number', metrics)
mp.register_event('end-file', function(event)
    local was_loaded = loaded
    loaded = false
    if was_loaded and event.reason == 'eof' then
        status('eof')
    elseif event.reason == 'error' or not was_loaded then
        status('error')
    end
    -- Let libmpv forward the final status before the native process exits.
    mp.add_timeout(0.2, function() mp.commandv('quit') end)
end)

local function setup()
    for _, flag in ipairs({'ytdl', 'load-unsafe-playlists', 'autocreate-playlist', 'cookies',
        'use-filedir-conf', 'load-auto-profiles', 'sub-auto', 'audio-file-auto',
        'resume-playback', 'save-position-on-quit'}) do
        if not mp.set_property(flag, 'no') then return false end
    end
    if not mp.set_property_bool('tls-verify', true) or not mp.set_property('vf', '') then return false end
    if config.proxy and not mp.set_property('http-proxy', config.proxy) then return false end
    if not mp.set_property_native('demuxer-lavf-o', {protocol_whitelist = config.protocols}) then return false end
    if not mp.set_property_native('http-header-fields', config.headers) then return false end
    if config.audio and not mp.set_property_native('audio-files', {config.audio}) then return false end
    return true
end

-- Defer until the frontend has attached its properties and established the
-- isolated configuration. A failed check exits before making any media request.
mp.add_timeout(0.25, function()
    if not setup() then
        status('guard')
        mp.commandv('quit')
        return
    end
    local command = {'loadfile', config.video, 'replace'}
    if config.resume then
        command[4] = -1
        command[5] = {start = config.resume}
    end
    if not mp.command_native(command) then
        status('error')
        mp.commandv('quit')
    end
end)
