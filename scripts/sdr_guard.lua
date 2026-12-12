-- Shared policy for mpv auto-profiles and the isolated benchmark.
local transfer = { ['bt.1886'] = true, srgb = true, ['gamma2.2'] = true, ['gamma2.8'] = true }
local primaries = { ['bt.709'] = true, ['bt.601-525'] = true, ['bt.601-625'] = true }
local matrix = { ['bt.601'] = true, ['bt.709'] = true, rgb = true }
local eight_bit = { nv12 = true, yuv420p = true, yuv422p = true, yuv444p = true,
    yuvj420p = true, yuvj422p = true, yuvj444p = true }

local function unknown(value)
    return value == nil or value == 'auto' or value == 'unknown'
end

local function hdr_signal(v)
    return v.gamma == 'pq' or v.gamma == 'hlg'
        or v.colormatrix == 'bt.2100-pq' or v.colormatrix == 'bt.2100-hlg'
        or (v['max-cll'] or 0) > 0 or (v['max-fall'] or 0) > 0
        or (v['max-luma'] or 0) > 203 or (v['scene-max-r'] or 0) > 0
        or (v['scene-max-g'] or 0) > 0 or (v['scene-max-b'] or 0) > 0
        or (v['max-pq-y'] or 0) > 0 or (v['avg-pq-y'] or 0) > 0
end

local function evaluate(raw, resolved, tracks, fps, limits, confirmed)
    if not raw or not resolved or not raw.w or not raw.h or not resolved.gamma then
        return 'waiting-for-source'
    end
    local selected_video = false
    for _, t in ipairs(tracks or {}) do
        if t.type == 'video' and t.selected then
            selected_video = true
            if (t['dolby-vision-profile'] or 0) > 0 then return 'dolby-vision' end
        end
    end
    if not selected_video then return 'waiting-for-source' end
    if raw.colormatrix == 'dolbyvision' or resolved.colormatrix == 'dolbyvision' then return 'dolby-vision' end
    if hdr_signal(raw) or hdr_signal(resolved) then return 'hdr-signaled' end

    if not transfer[resolved.gamma] or not primaries[resolved.primaries] or not matrix[resolved.colormatrix]
        or (not unknown(raw.gamma) and not transfer[raw.gamma])
        or (not unknown(raw.primaries) and not primaries[raw.primaries])
        or (not unknown(raw.colormatrix) and not matrix[raw.colormatrix]) then
        return 'unsupported-color'
    end
    local color = 'tagged-sdr'
    if unknown(raw.gamma) or unknown(raw.primaries) then
        local format = raw['hw-pixelformat'] or raw.pixelformat
        if confirmed then color = 'confirmed-sdr'
        elseif eight_bit[format] then color = 'inferred-sdr'
        else return 'sdr-confirmation-required' end
    end

    if limits then
        local w, h, area = raw.w, raw.h, raw.w * raw.h
        if (raw.rotate or 0) ~= 0 or (resolved.rotate or 0) ~= 0 then return 'rotated-video', color end
        if w % 2 ~= 0 or h % 2 ~= 0 then return 'odd-dimensions', color end
        if w < limits.minWidth or w > limits.maxWidth or h < limits.minHeight or h > limits.maxHeight
            or area < limits.minPixels or area > limits.maxPixels then return 'resolution-outside-profile', color end
        if not fps or fps <= 0 then return 'waiting-for-source' end
        if fps < limits.minFps or fps > limits.maxFps then return 'fps-outside-profile', color end
    end
    return 'eligible', color
end

return evaluate
