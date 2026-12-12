-- Run from the project root: lua tests/Test-SdrGuard.lua
-- Or: mpv --no-config --idle=yes --script=tests/Test-SdrGuard.lua

local function run()
    local evaluate = dofile('scripts/sdr_guard.lua')
    local count = 0
    local limits = {
        minWidth = 1280, maxWidth = 1920, minHeight = 480, maxHeight = 1080,
        minPixels = 921600, maxPixels = 2073600, minFps = 23, maxFps = 31
    }
    local video = {{type = 'video', selected = true}}

    local function make_raw(overrides)
        local result = {
            w = 1920, h = 800, pixelformat = 'cuda', ['hw-pixelformat'] = 'nv12',
            gamma = 'auto', primaries = 'auto', colormatrix = 'auto'
        }
        for key, value in pairs(overrides or {}) do result[key] = value end
        return result
    end

    local function make_resolved(overrides)
        local result = {gamma = 'bt.1886', primaries = 'bt.709', colormatrix = 'bt.709'}
        for key, value in pairs(overrides or {}) do result[key] = value end
        return result
    end

    local function check(name, actual, color, expected, expected_color)
        assert(actual == expected, name .. ': expected ' .. expected .. ', got ' .. tostring(actual))
        assert(color == expected_color, name .. ': expected ' .. tostring(expected_color)
            .. ', got ' .. tostring(color))
        count = count + 1
    end

    local function case(name, raw, resolved, options, expected, expected_color)
        local decision, color = evaluate(
            make_raw(raw), make_resolved(resolved), options.tracks or video, options.fps or 24,
            limits, options.confirmed
        )
        check(name, decision, color, expected, expected_color)
    end

    case('NVDEC NV12 guessed as conventional SDR', nil, nil, {}, 'eligible', 'inferred-sdr')
    case('NVDEC P010 ambiguous transfer', {['hw-pixelformat'] = 'p010'}, nil, {},
        'sdr-confirmation-required')
    case('Explicit confirmation for ambiguous NVDEC P010', {['hw-pixelformat'] = 'p010'}, nil,
        {confirmed = true}, 'eligible', 'confirmed-sdr')
    case('Explicitly tagged 10-bit SDR', {
        ['hw-pixelformat'] = 'p010', gamma = 'bt.1886', primaries = 'bt.709', colormatrix = 'bt.709'
    }, nil, {}, 'eligible', 'tagged-sdr')
    case('Explicit PQ survives an incorrect resolved SDR guess', {gamma = 'pq'}, nil,
        {confirmed = true}, 'hdr-signaled')
    case('Resolved HLG is protected despite automatic raw tags', nil, {gamma = 'hlg'},
        {confirmed = true}, 'hdr-signaled')
    case('HDR mastering metadata without transfer tags', {['max-luma'] = 1000}, nil,
        {confirmed = true}, 'hdr-signaled')
    case('Resolved content light metadata without transfer tags', nil, {['max-cll'] = 550}, {},
        'hdr-signaled')
    case('Wide gamut is incompatible even when gamma looks SDR', {primaries = 'bt.2020'}, nil,
        {confirmed = true}, 'unsupported-color')
    case('Dolby Vision on selected track', nil, nil, {
        tracks = {{type = 'video', selected = true, ['dolby-vision-profile'] = 8}},
        confirmed = true
    }, 'dolby-vision')
    case('Dolby Vision marker on another track', nil, nil, {
        tracks = {{type = 'video', selected = false, ['dolby-vision-profile'] = 8}, video[1]}
    }, 'eligible', 'inferred-sdr')
    case('Dolby Vision matrix without track flag', {colormatrix = 'dolbyvision'}, nil,
        {confirmed = true}, 'dolby-vision')
    case('No active video track', nil, nil, {tracks = {}}, 'waiting-for-source')
    case('Scope near UHD area still exceeds width limit', {w = 3840, h = 500}, nil, {},
        'resolution-outside-profile', 'inferred-sdr')
    case('Odd dimensions', {h = 801}, nil, {}, 'odd-dimensions', 'inferred-sdr')
    case('Rotation from effective parameters', nil, {rotate = 90}, {},
        'rotated-video', 'inferred-sdr')
    case('Nominal cadence exceeds profile range', nil, nil, {fps = 60},
        'fps-outside-profile', 'inferred-sdr')

    local decision, color = evaluate(nil, make_resolved(), video, 24, limits, true)
    check('Decoder parameters not ready', decision, color, 'waiting-for-source')
    print(string.format('PASS %d SDR/HDR guard cases.', count))
end

if mp then
    local ok, message = pcall(run)
    if not ok then mp.msg.error(message) end
    mp.commandv('quit', ok and '0' or '1')
else
    run()
end
