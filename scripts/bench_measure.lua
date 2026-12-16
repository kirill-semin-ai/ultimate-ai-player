-- Controller for an isolated mpv-AnimeJaNai 3.13.0 process. Count VO flips
-- from --dump-stats, using the same monotonic clock as mp.get_time().
local mp = require 'mp'
local utils = require 'mp.utils'
local file = assert(io.open(assert(os.getenv('AJ_BENCH_CONFIG')), 'rb'))
local control = assert(utils.parse_json(file:read('*a')))
file:close()
local evaluate_sdr = dofile(assert(control.guard))

local started = mp.get_time()
local first = control.start + control.warmup
local last = first + control.seconds
local window, prepared, done, ready = nil, false, false, nil
local selected, filter_added, last_pos, state_key
local bypass_code, bypass_reason, sdr_decision, expected_chain
local enhanced_applied, previous_color_options = false, {}
local av = {}

local function num(key) return mp.get_property_number(key) end
local function prop(key) return mp.get_property_native(key) end
local function size(p) return p.w and p.h and (p.w .. 'x' .. p.h) end

local function read_state(input, resolved, track)
    input = input or prop('video-dec-params') or {}
    resolved = resolved or prop('video-params') or {}
    local output = prop('video-out-params') or {}
    local view = prop('osd-dimensions') or {}
    local target = prop('video-target-params') or {}
    track = track or prop('track-list') or {}
    local aji, audio, dv = 0, false, input.colormatrix == 'dolbyvision' or resolved.colormatrix == 'dolbyvision'
    for _, f in ipairs(prop('vf') or {}) do
        if f.enabled ~= false and f.name == 'animejanai' then aji = aji + 1 end
    end
    for _, t in ipairs(track) do
        if t.type == 'audio' and not t.external then audio = true end
        if t.type == 'video' and t.selected and (t['dolby-vision-profile'] or 0) > 0 then dv = true end
    end
    return {
        mono = mp.get_time(), epoch = os.time(), pos = num('time-pos'),
        sourceFps = num('container-fps'), estimatedVfFps = num('estimated-vf-fps'),
        sourceWidth = input.w, sourceHeight = input.h, sourceTransfer = input.gamma,
        sourcePrimaries = input.primaries, sourceMatrix = input.colormatrix,
        effectiveTransfer = resolved.gamma, effectivePrimaries = resolved.primaries,
        effectiveMatrix = resolved.colormatrix,
        sourceFormat = input.pixelformat, sourceHwFormat = input['hw-pixelformat'],
        sourcePar = input.par,
        outputWidth = output.w, outputHeight = output.h, outputPar = output.par,
        outputTransfer = output.gamma, reportedTargetTransfer = target.gamma,
        renderWidth = view.w, renderHeight = view.h, displayHz = num('display-fps'),
        hardwareDecode = prop('hwdec-current'), vo = prop('current-vo'), ao = prop('current-ao'),
        inverseToneMapping = prop('options/inverse-tone-mapping'),
        targetTrcOption = prop('options/target-trc'), targetPeakOption = prop('options/target-peak'),
        debandOption = prop('options/deband'),
        speed = num('speed'), drop = num('frame-drop-count'),
        decoderDrop = num('decoder-frame-drop-count'), avSync = num('avsync'),
        hasAudio = audio, dolbyVision = dv, ajiCount = aji,
        inputSize = size(input), outputSize = size(output), renderSize = size(view)
    }
end

local function choose_chain(s)
    local fps = s.sourceFps
    if not s.inputSize or not fps then return nil end
    local area = s.sourceWidth * s.sourceHeight
    for _, chain in ipairs(control.chains) do
        if area >= chain.minPixels and area <= chain.maxPixels and fps >= chain.minFps and fps <= chain.maxFps then
            return chain
        end
    end
end

local bypass_reasons = {
    ['dolby-vision'] = 'Обнаружен Dolby Vision. Цепочка предназначена для SDR.',
    ['hdr-signaled'] = 'Обнаружены PQ, HLG или метаданные HDR. Цепочка предназначена для SDR.',
    ['unsupported-color'] = 'Гамма, primaries или матрица вне поддерживаемого набора SDR.',
    ['sdr-confirmation-required'] = 'Цвет не размечен, а формат не подтверждает обычный 8-битный SDR. Если файл точно SDR, повторите с -ConfirmSdr.',
    ['rotated-video'] = 'Вход содержит поворот кадра.',
    ['odd-dimensions'] = 'Ширина или высота входного кадра нечётная.',
    ['resolution-outside-profile'] = 'Ширина, высота или площадь входа вне диапазона профиля.',
    ['fps-outside-profile'] = 'Номинальная частота кадров вне диапазона профиля.',
    ['no-matching-chain'] = 'Ни одна цепочка не подходит по площади и частоте кадров.',
    ['waiting-for-source'] = 'Плеер не предоставил параметры выбранной видеодорожки или частоту кадров.'
}

local function describe_bypass(code, s)
    return string.format('%s Вход: %s, %s FPS; декодер: gamma=%s, primaries=%s, matrix=%s, format=%s; mpv: gamma=%s, primaries=%s, matrix=%s.',
        bypass_reasons[code], s.inputSize or '?', tostring(s.sourceFps or '?'),
        s.sourceTransfer or '?', s.sourcePrimaries or '?', s.sourceMatrix or '?', s.sourceHwFormat or s.sourceFormat or '?',
        s.effectiveTransfer or '?', s.effectivePrimaries or '?', s.effectiveMatrix or '?')
end

local function read_evidence()
    if not selected then return '' end
    local stats = io.open(control.modelLog, 'rb')
    if not stats then return end
    local content = stats:read('*a')
    stats:close()
    for _, model in ipairs(selected.models) do
        if not content:find('Applied Model: ' .. model .. ';', 1, true)
            and not content:find('Applied Temporal Model: ' .. model .. ' (', 1, true) then return end
    end
    local actual_rife = content:lower():match('applied rife v(%d+) interpolation')
    if (tonumber(actual_rife) or 0) ~= selected.rife then return end
    return content
end

local function viable(s)
    if not s.inputSize or not s.outputSize then return false end
    if control.mode ~= 'prepare' and (not s.renderSize or s.renderWidth < 10 or s.renderHeight < 10
        or s.vo ~= 'gpu-next') then return false end
    if not selected then return s.ajiCount == 0 and s.inputSize == s.outputSize end
    local expected = control.experimentalOutput
    local width = expected and expected.width or s.sourceWidth * control.scale
    local height = expected and expected.height or s.sourceHeight * control.scale
    return s.ajiCount == 1 and s.hardwareDecode == control.hardwareDecode
        and s.outputWidth == width and s.outputHeight == height
        and (not s.sourcePar or not s.outputPar or math.abs(s.sourcePar - s.outputPar) < 0.001)
end

local function finish(reason, final)
    if done then return end
    done = true
    final = final or read_state()
    local result = {
        first = window, last = final, reason = reason, modelReadySeconds = ready and ready - started,
        targetFps = (not bypass_code and final.sourceFps) and final.sourceFps * (selected and selected.factor or 1) or nil,
        chainStatus = bypass_code and 'bypassed' or (ready and (selected and 'active' or 'bypassed') or 'unverified'),
        expectedRife = expected_chain and expected_chain.rife or (control.scale == 1 and 0 or nil),
        expectedScale = control.scale, bypassCode = bypass_code, bypassReason = bypass_reason,
        sdrDecision = sdr_decision, windowComplete = reason == nil and window ~= nil
    }
    if #av > 0 then
        table.sort(av)
        result.avSyncP95Ms = av[math.ceil(#av * .95)]
        result.avSyncMaxMs = av[#av]
    end
    local out = assert(io.open(control.report, 'wb'))
    out:write(assert(utils.format_json(result)))
    out:close()
    mp.commandv('quit', reason and '2' or '0')
end

local function poll()
    if done then return end
    local raw, resolved, track = prop('video-dec-params'), prop('video-params'), prop('track-list')
    local s = read_state(raw, resolved, track)
    if not s.inputSize or not s.pos then return end
    local decision, color = evaluate_sdr(raw, resolved, track, s.sourceFps, control.eligibility, control.confirmedSdr)
    sdr_decision = color or decision
    local enhance = control.enhancedOptions ~= nil and (color == 'tagged-sdr' or color == 'confirmed-sdr')
    if not prepared then
        if control.compareCinemaQhd and s.sourceFps and (s.sourceWidth ~= 1920 or s.sourceHeight ~= 1080
            or s.sourceFps < 23.975 or s.sourceFps > 24.001) then
            return finish('Сравнение требует локальный SDR-клип 1920x1080 с частотой 23,976–24 FPS.', s)
        end
        if decision == 'waiting-for-source' and s.pos < first then return end
        if control.scale > 1 then
            expected_chain = choose_chain(s)
            if decision ~= 'eligible' or not expected_chain then
                bypass_code = decision ~= 'eligible' and decision or 'no-matching-chain'
                bypass_reason = describe_bypass(bypass_code, s)
                return finish(bypass_reason, s)
            end
            selected = expected_chain
        end
        if enhance then
            for key, value in pairs(control.enhancedOptions) do
                previous_color_options[key] = mp.get_property('options/' .. key)
                if not mp.set_property('options/' .. key, value) then return finish('Недоступна настройка HDR ' .. key, s) end
            end
            enhanced_applied = true
        end
        prepared = true
        if selected then
            local ok = mp.commandv('vf', 'add', control.filter)
            if not ok then return finish('Не удалось добавить фильтр AnimeJaNai.', s) end
            filter_added = true
            return
        end
    end
    if enhance ~= enhanced_applied then
        for key, value in pairs(previous_color_options) do mp.set_property('options/' .. key, value) end
        return finish('Изменился допуск к EnhancedSDR во время прогона.', read_state())
    end
    if selected and decision ~= 'eligible' then
        return finish('Изменились параметры входа. ' .. describe_bypass(decision, s), s)
    end
    if selected and choose_chain(s) ~= selected then
        return finish('Во время прогона изменилась выбранная цепочка.', s)
    end
    if filter_added and s.ajiCount == 0 then return finish('Фильтр AnimeJaNai отключён.', s) end
    if control.mode == 'prepare' then
        if viable(s) and read_evidence() then
            ready = s.mono
            finish(nil, s)
        end
        return
    end
    if not ready and viable(s) and read_evidence() then ready = s.mono end
    if s.pos < first and not window then return end
    if not window then
        if not ready or not viable(s) then return finish('Цепочка или размер выхода не соответствуют профилю к началу участка.', s) end
        if s.pos > first + 0.75 then return finish('Пропущено начало заданного участка.', s) end
        window = s
        state_key = table.concat({s.inputSize,s.outputSize,s.renderSize,s.sourceFps or '',
            s.sourceTransfer or '',s.sourcePrimaries or '',s.reportedTargetTransfer or ''}, ':')
    end
    if not viable(s) or state_key ~= table.concat({s.inputSize,s.outputSize,s.renderSize,s.sourceFps or '',
        s.sourceTransfer or '',s.sourcePrimaries or '',s.reportedTargetTransfer or ''}, ':') then
        return finish('Во время замера изменился фильтр, размер, цвет или каденция.', s)
    end
    if s.speed ~= 1 or prop('pause') or prop('window-minimized') or prop('seeking') then
        return finish('Во время замера обнаружена пауза, перемотка, свёрнутое окно или изменение скорости.', s)
    end
    if last_pos and s.pos < last_pos - 0.05 then return finish('Изменилась позиция воспроизведения.', s) end
    last_pos = s.pos
    if s.avSync and s.ao and s.ao ~= 'null' then av[#av+1] = math.abs(s.avSync) * 1000 end
    if s.pos >= last then
        if s.pos > last + 0.75 then return finish('Пропущен конец заданного участка.', s) end
        if not read_evidence() then return finish('Модели не подтверждены статистикой в конце замера.', s) end
        finish(nil, s)
    end
end

mp.add_periodic_timer(0.02, poll)
mp.register_event('seek', function() if window then finish('Перемотка во время измерения.') end end)
mp.register_event('end-file', function(e)
    if e.reason ~= 'redirect' then finish('Источник закончился до завершения замера: ' .. tostring(e.reason)) end
end)
